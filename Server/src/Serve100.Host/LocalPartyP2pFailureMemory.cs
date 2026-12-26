using Microsoft.Extensions.Logging;

namespace Serve100.Host;

// A timeout is one observation for the entire party. Do not penalize unrelated
// peers for a single bad handshake, even when every public edge failed.
public sealed class LocalPartyP2pFailureMemory(TimeProvider? clock = null, ILogger? logger = null)
{
    public static readonly TimeSpan PairFailureLifetime = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan AccountDemotionLifetime = TimeSpan.FromMinutes(10);
    private const int MaxPairEntries = 4096;
    private const int MaxAccountEntries = 2048;
    private static readonly TimeSpan EvidenceLifetime = TimeSpan.FromMinutes(30);
    private readonly record struct Failure(string Peer, string Round, DateTimeOffset Expires);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ILogger? _logger = logger;
    private readonly object _gate = new();
    private readonly Dictionary<(string Low, string High), DateTimeOffset> _pairFailures = [];
    private readonly Dictionary<string, Failure> _accountPeerFailures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _demotedAccounts = new(StringComparer.OrdinalIgnoreCase);

    public void RecordPairDirectFailure(string? accountA, string? accountB, string round = "")
    {
        if (string.IsNullOrWhiteSpace(accountA) || string.IsNullOrWhiteSpace(accountB)) return;
        string a = accountA.Trim();
        string b = accountB.Trim();
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return;

        var key = CanonicalPair(a, b);
        var now = _clock.GetUtcNow();
        var expires = now + PairFailureLifetime;
        bool newlyDemotedA = false, newlyDemotedB = false;

        lock (_gate)
        {
            if (!_pairFailures.ContainsKey(key) && _pairFailures.Count >= MaxPairEntries)
                EvictExpiredOrOldestPairLocked(now);
            _pairFailures[key] = expires;

            newlyDemotedA = RecordAccountPeerFailureLocked(a, b, round, now);
            newlyDemotedB = RecordAccountPeerFailureLocked(b, a, round, now);
        }

        _logger?.LogInformation("PartyP2pFailureRemembered LifetimeMinutes={Minutes}", PairFailureLifetime.TotalMinutes);
        if (newlyDemotedA || newlyDemotedB)
            _logger?.LogWarning("PartyP2pAccountDemoted Count={Count} LifetimeMinutes={Minutes}",
                (newlyDemotedA ? 1 : 0) + (newlyDemotedB ? 1 : 0), AccountDemotionLifetime.TotalMinutes);
    }

    public bool IsDirectBlocked(string? accountA, string? accountB, out string? reason)
    {
        reason = null;
        if (string.IsNullOrWhiteSpace(accountA) || string.IsNullOrWhiteSpace(accountB))
            return false;
        string a = accountA.Trim();
        string b = accountB.Trim();
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
            return false;

        var now = _clock.GetUtcNow();
        var key = CanonicalPair(a, b);
        lock (_gate)
        {
            if (IsAccountDemotedLocked(a, now) || IsAccountDemotedLocked(b, now))
            {
                reason = "AccountDemoted10m";
                return true;
            }
            if (_pairFailures.TryGetValue(key, out var expires))
            {
                if (now < expires)
                {
                    reason = "PairFail10m";
                    return true;
                }
                _pairFailures.Remove(key);
            }
            return false;
        }
    }

    public bool IsAccountDemoted(string? account)
    {
        if (string.IsNullOrWhiteSpace(account)) return false;
        lock (_gate) return IsAccountDemotedLocked(account.Trim(), _clock.GetUtcNow());
    }

    private bool IsAccountDemotedLocked(string account, DateTimeOffset now)
    {
        if (!_demotedAccounts.TryGetValue(account, out var expires)) return false;
        if (now < expires) return true;
        _demotedAccounts.Remove(account);
        return false;
    }

    private bool RecordAccountPeerFailureLocked(string account, string peerAccount, string round, DateTimeOffset now)
    {
        // No round identity means pair-only evidence. Never extend a live block on retransmission.
        if (string.IsNullOrEmpty(round) || IsAccountDemotedLocked(account, now)) return false;
        if (_accountPeerFailures.TryGetValue(account, out var previous) && now < previous.Expires)
        {
            if (previous.Round == round || string.Equals(previous.Peer, peerAccount, StringComparison.OrdinalIgnoreCase))
                return false;
            _accountPeerFailures.Remove(account);
            if (_demotedAccounts.Count >= MaxAccountEntries)
                _demotedAccounts.Remove(_demotedAccounts.MinBy(p => p.Value).Key);
            _demotedAccounts[account] = now + AccountDemotionLifetime;
            return true;
        }

        if (_accountPeerFailures.Count >= MaxAccountEntries)
            _accountPeerFailures.Remove(_accountPeerFailures.MinBy(p => p.Value.Expires).Key);
        _accountPeerFailures[account] = new(peerAccount, round, now + EvidenceLifetime);
        return false;
    }

    private void EvictExpiredOrOldestPairLocked(DateTimeOffset now)
    {
        List<(string, string)>? expired = null;
        (string, string) oldestKey = default;
        var oldestExpiry = DateTimeOffset.MaxValue;
        foreach (var kvp in _pairFailures)
        {
            if (now >= kvp.Value) (expired ??= []).Add(kvp.Key);
            else if (kvp.Value < oldestExpiry) { oldestExpiry = kvp.Value; oldestKey = kvp.Key; }
        }
        if (expired is not null)
        {
            foreach (var k in expired) _pairFailures.Remove(k);
            return;
        }
        if (oldestExpiry != DateTimeOffset.MaxValue)
            _pairFailures.Remove(oldestKey);
    }

    private static (string Low, string High) CanonicalPair(string a, string b)
        => string.Compare(a, b, StringComparison.OrdinalIgnoreCase) <= 0
            ? (a.ToLowerInvariant(), b.ToLowerInvariant())
            : (b.ToLowerInvariant(), a.ToLowerInvariant());
}
