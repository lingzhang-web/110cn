using System.Collections.Immutable;
using System.Data;
using System.Diagnostics;
using System.Text.Json;
using MySqlConnector;
using Serve100.Game;

namespace Serve100.Infrastructure.Storage;

internal sealed partial class MySqlStateStore : IClient110MainMissionStore
{
    private const int MainMissionCacheLimit = 64;
    private readonly object _mainMissionCacheGate = new();
    private readonly Dictionary<string, MainMissionAccount> _mainMissionCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MissionFameMemo> _missionFame = new(StringComparer.Ordinal);
    private Client110MainMissionCatalog? _mainMissionCatalog;
    private Func<uint, bool>? _mainMissionNamedMonster;

    internal void InitializeClient110MainMission(Client110MainMissionCatalog catalog, Func<uint, bool>? isNamedMonster = null)
    {
        _mainMissionCatalog = catalog;
        _mainMissionNamedMonster = isNamedMonster;
        lock (_mainMissionCacheGate)
        {
            _mainMissionCache.Clear();
            _missionFame.Clear();
        }
    }

    private MainMissionAccount? GetCachedMainMission(string account)
    {
        if (!_fastRuntimePath)
            return null;
        lock (_mainMissionCacheGate)
            return _mainMissionCache.GetValueOrDefault(account);
    }

    private void RememberMainMission(string account, MainMissionAccount value)
    {
        if (!_fastRuntimePath)
            return;
        lock (_mainMissionCacheGate)
        {
            if (!_mainMissionCache.ContainsKey(account) && _mainMissionCache.Count >= MainMissionCacheLimit)
                _mainMissionCache.Clear();
            _mainMissionCache[account] = value;
        }
    }

    private sealed record MainMissionAccount(
        ImmutableDictionary<ushort, Client110MainMissionState> Characters, Client110MainMissionState? Weekly)
    {
        public static MainMissionAccount Empty { get; } = new(ImmutableDictionary<ushort, Client110MainMissionState>.Empty, null);

        public Client110MainMissionState? For(ushort character)
        {
            var daily = Characters.GetValueOrDefault(character);
            if (Weekly is null) return daily;
            daily ??= new(0, 0, Weekly.ResourceHash, [], []);
            return daily with
            {
                Week = Weekly.Week,
                Weekly = Weekly.Weekly,
                WeeklyTier = Weekly.WeeklyTier,
                WeeklyPoints = Weekly.WeeklyPoints,
                WeeklyMilestones = Weekly.WeeklyMilestones,
                AccountFame = Weekly.AccountFame
            };
        }

        public MainMissionAccount With(ushort character, Client110MainMissionState state)
        {
            var daily = state with
            {
                Week = 0, Weekly = [], WeeklyTier = -1, WeeklyPoints = 0,
                WeeklyMilestones = ImmutableHashSet<int>.Empty, AccountFame = 0
            };
            var weekly = new Client110MainMissionState(0, state.Week, state.ResourceHash, [], state.Weekly)
            {
                WeeklyTier = state.WeeklyTier, WeeklyPoints = state.WeeklyPoints,
                WeeklyMilestones = state.WeeklyMilestones, AccountFame = state.AccountFame
            };
            return new(Characters.SetItem(character, daily), weekly);
        }
    }

    public async Task<Client110MainMissionState?> ReadClient110MainMissionAsync(LocalAccountSnapshot account, CancellationToken token)
    {
        if (account.Selected is not { } character) return null;
        try
        {
            await using var db = await _factory.OpenAsync(token);
            using var query = db.CreateCommand();
            query.CommandText = """
                SELECT (SELECT `value` FROM foundation_state WHERE key_hash=@hash AND `key`=@key)
                FROM local_entry_accounts
                WHERE account=@account AND owner=@owner AND epoch=@epoch AND phase=@phase AND selected_id=@character
                """;
            byte[] key = StrictUtf8.GetBytes(MainMissionKey(account.Account));
            query.Parameters.Add("@hash", MySqlDbType.Binary).Value = System.Security.Cryptography.SHA256.HashData(key);
            query.Parameters.Add("@key", MySqlDbType.LongBlob).Value = key;
            query.Parameters.AddWithValue("@account", account.Account);
            query.Parameters.AddWithValue("@owner", OwnerBytes(account.OwnerGuid));
            query.Parameters.AddWithValue("@epoch", account.Epoch);
            query.Parameters.AddWithValue("@phase", (int)account.Phase);
            query.Parameters.AddWithValue("@character", character.Id);
            await using var reader = await query.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) throw new LocalEntryLeaseException();
            return reader.IsDBNull(0) ? null : (JsonSerializer.Deserialize<MainMissionAccount>(reader.GetFieldValue<byte[]>(0))
                ?? throw new InvalidDataException("Main Mission account state was null")).For(character.Id);
        }
        catch (MySqlException error) { throw new LocalEntryPersistenceException("MainMissionQuery", error); }
    }

    public async Task<uint> ReadClient110MainMissionFameAsync(LocalAccountSnapshot account, CancellationToken token)
    {
        try
        {
            await using var db = await _factory.OpenAsync(token);
            await using var transaction = await db.BeginTransactionAsync(IsolationLevel.RepeatableRead,
                isReadOnly: true, cancellationToken: token);
            return await ReadMainMissionAccountFameAsync(db, transaction, account, token, readOnly: true);
        }
        catch (MySqlException error) { throw new LocalEntryPersistenceException("MainMissionFameQuery", error); }
    }

    // Keep only a number and version stamps. A prepared writer must always compute
    // against its own transaction, and must never populate this cache before commit.
    private sealed record MissionFameMemo(Guid Owner, long Epoch, long AssetRevision,
        ImmutableArray<(ushort Id, long Revision)> Characters, uint Best)
    {
        public bool Matches(LocalAccountSnapshot roster)
        {
            if (roster.OwnerGuid != Owner || roster.Epoch != Epoch || roster.AssetRevision != AssetRevision ||
                roster.Characters.Length != Characters.Length) return false;
            for (int i = 0; i < Characters.Length; ++i)
                if (Characters[i] != (roster.Characters[i].Id, roster.Characters[i].Revision)) return false;
            return true;
        }
    }

    private async Task<uint> ReadMainMissionAccountFameAsync(MySqlConnection db, MySqlTransaction transaction,
        LocalAccountSnapshot account, CancellationToken token, bool readOnly = false)
    {
        var catalog = _mainMissionCatalog;
        if (catalog?.FameResolver is not { } fame) return 0;
        long start = Stopwatch.GetTimestamp();
        string stage = "roster";
        int count = 0;
        long rosterMs = -1, jadeMs = -1;
        try
        {
            // The roster already contains worn gear, special assets, stats and collection boxes.
            var roster = await ReadLocalSnapshot(db, transaction, token, account.Account, validateGlobalAssets: false);
            FenceAssetVersions(roster, account);
            token.ThrowIfCancellationRequested();
            rosterMs = (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            count = roster.Characters.Length;
            if (readOnly)
            {
                lock (_mainMissionCacheGate)
                    if (ReferenceEquals(catalog, _mainMissionCatalog) &&
                        _missionFame.TryGetValue(account.Account, out var cached) && cached.Matches(roster))
                    {
                        stage = "hit";
                        return cached.Best;
                    }
            }

            stage = "jade";
            long jadeStart = Stopwatch.GetTimestamp();
            var jades = await ReadMissionJadesAsync(db, transaction, roster, token);
            jadeMs = (long)Stopwatch.GetElapsedTime(jadeStart).TotalMilliseconds;
            stage = "compute";
            uint best = 0;
            bool cacheable = readOnly;
            foreach (var character in roster.Characters)
            {
                token.ThrowIfCancellationRequested();
                // An expiring collection bead can affect other characters without a revision change.
                if (character.Gameplay.CollectBox?.Beads.Any(b =>
                    LocalFixedExpirationPolicy.EffectiveExpiry(b.Item) is not null ||
                    LocalFixedExpirationPolicy.EffectiveResourceExpiration(b.Item.Template) is not null) == true)
                    cacheable = false;
                var worn = character.Worn;
                var assets = new LocalAssetsSnapshot(roster.OwnerGuid, roster.Epoch, character.Id, character.Revision,
                    worn.Where(i => i.Template.Kind == LocalItemKind.Weapon).Select(LocalItemRules.ToWeapon).ToImmutableArray())
                {
                    Items = worn.Where(i => i.Template.Kind != LocalItemKind.Weapon)
                        .Concat(jades[character.Id]).ToImmutableArray(),
                    AccountRevision = roster.AssetRevision
                };
                best = Math.Max(best, fame(roster with { Selected = character }, assets));
            }
            if (cacheable)
            {
                var memo = new MissionFameMemo(roster.OwnerGuid, roster.Epoch, roster.AssetRevision,
                    roster.Characters.Select(c => (c.Id, c.Revision)).ToImmutableArray(), best);
                lock (_mainMissionCacheGate)
                {
                    if (ReferenceEquals(catalog, _mainMissionCatalog))
                    {
                        if (_missionFame.Count >= MainMissionCacheLimit && !_missionFame.ContainsKey(account.Account))
                            _missionFame.Clear();
                        _missionFame[account.Account] = memo;
                    }
                }
            }
            stage = "computed";
            return best;
        }
        finally
        {
            _factory.ObserveSlow("mission_fame", start, (stage, count, readOnly, rosterMs, jadeMs),
                static s => $"stage={s.stage} characters={s.count} readOnly={s.readOnly} rosterMs={s.rosterMs} jadeMs={s.jadeMs}");
        }
    }

    private async Task<ILookup<ushort, LocalItemAsset>> ReadMissionJadesAsync(
        MySqlConnection db, MySqlTransaction transaction, LocalAccountSnapshot roster, CancellationToken token)
    {
        using var query = db.CreateCommand();
        query.Transaction = transaction;
        query.CommandText = """
            SELECT i.character_id,i.instance_id,i.template_json,i.count,i.location,i.slot,i.attributes_json,i.raw119,i.detail,
                   i.account=c.account
            FROM local_item_assets i JOIN local_entry_characters c ON c.id=i.character_id
            WHERE c.account=@account AND i.location=@odd AND i.slot BETWEEN 200 AND 208
            ORDER BY i.character_id,i.slot
            """;
        query.Parameters.AddWithValue("@account", roster.Account);
        query.Parameters.AddWithValue("@odd", LocalWeiyangAssetRules.OddInventory);
        await using var rows = await query.ExecuteReaderAsync(token);
        var items = new List<(ushort Character, LocalItemAsset Item)>();
        while (await rows.ReadAsync(token))
        {
            RequireMatchingAssetAccount(rows, 9);
            items.Add((checked((ushort)rows.GetInt64(0)), ReadLocalItemAsset(rows, 1)));
        }
        return items.ToLookup(x => x.Character, x => x.Item);
    }

    public async ValueTask<IPreparedLocalAssetsWrite> PrepareClient110MainMissionAsync(LocalAccountSnapshot account,
        LocalAssetsSnapshot before, Client110MainMissionPlan plan, CancellationToken token)
    {
        MySqlWriteTransaction? write = null;
        IPreparedLocalAssetsWrite? prepared = null;
        bool coreStarted = false;
        try
        {
            var character = account.Selected ?? throw new LocalEntryLeaseException();
            var catalog = _mainMissionCatalog ?? throw new InvalidDataException("Main Mission catalog is unavailable");
            write = await _lease.BeginWriteAsync(token, IsolationLevel.RepeatableRead);
            await LockLocalAccountAsync(write, account.Account, token);
            await LockAssetCharactersAsync(write, character.Id, null, token);
            string key = MainMissionKey(account.Account);
            var actual = await ReadReturnValueAsync<MainMissionAccount>(write.Connection, write.Transaction, key, token)
                ?? MainMissionAccount.Empty;
            var current = actual.For(character.Id);
            if (!Client110MainMissionPlans.Same(current, plan.Previous))
                throw new InvalidDataException("Main Mission state changed during preparation");
            CheckMainMissionPeriod(plan, _clock.GetUtcNow().ToUnixTimeSeconds());
            bool needLiveAccountFame = actual.Weekly?.Week != plan.Next.Week
                || (plan.Request.Operation == Client110MainMissionOperation.Project && Client110MainMissionRules.CanUpgradeWeekly(current));
            uint accountFame = needLiveAccountFame
                ? await ReadMainMissionAccountFameAsync(write.Connection, write.Transaction, account, token)
                : actual.Weekly!.AccountFame;
            var expected = Client110MainMissionPlans.Create(account, before, current, plan.Request, catalog,
                plan.At, plan.Seed, accountFame, plan.Channel);
            if (!Client110MainMissionPlans.Same(expected.Next, plan.Next) ||
                !LocalItemRules.SameAssets(expected.Assets, plan.Assets) || expected.Fame != plan.Fame || accountFame != plan.AccountFame
                || expected.MailDelivered != plan.MailDelivered
                || (plan.MailDelivered && !LocalAssetsRules.SameAccountFacts(
                    account with { Characters = [expected.Character ?? character], Selected = expected.Character ?? character },
                    account with { Characters = [plan.Character ?? character], Selected = plan.Character ?? character })))
                throw new InvalidDataException("Main Mission plan differs from persisted selection");
            coreStarted = true;
            prepared = await PrepareGameplayChangeCore(account, before, plan.Character ?? character, plan.Assets, null, token, sharedWrite: write);
            var nextAccount = actual.With(character.Id, plan.Next);
            await SaveReturnValueAsync(write, key, nextAccount, token);
            if (_returnCatalog is { } returns && plan.Request.Operation is Client110MainMissionOperation.DailyClaim or Client110MainMissionOperation.WeeklyClaim)
            {
                string type = plan.Request.Operation == Client110MainMissionOperation.DailyClaim ? "daily mission" : "weekly mission";
                var progress = returns.Missions.Values.Where(row => row.Type == type && character.Level >= row.Level)
                    .Select(row => (Mission: row, Count: 1)).ToArray();
                await ApplyClient110ReturnProgressAsync(write, account.Account, progress, token);
            }
            return new MainMissionAssetWrite(prepared, plan, _clock, () => RememberMainMission(account.Account, nextAccount));
        }
        catch (Exception ex)
        {
            if (prepared is not null) prepared.Dispose();
            else if (write is not null && !coreStarted) DisposeFailedLocalWrite(write, ex);
            if (ex is MySqlException) throw new LocalEntryPersistenceException("MainMissionPrepare", ex);
            throw;
        }
    }

    private static void CheckMainMissionPeriod(Client110MainMissionPlan plan, long now)
    {
        if (Client110MainMissionRules.DayAt(now) != plan.Next.Day || Client110MainMissionRules.WeekAt(now) != plan.Next.Week)
            throw new LocalEntryPersistenceException("MainMissionPeriod", new InvalidDataException("Main Mission period changed"));
    }

    private sealed class MainMissionAssetWrite(IPreparedLocalAssetsWrite inner, Client110MainMissionPlan plan, TimeProvider clock, Action? onCommitted = null)
        : IPreparedLocalAssetsWrite
    {
        public LocalAccountSnapshot ProposedAccount => inner.ProposedAccount;
        public LocalAssetsSnapshot ProposedAssets => inner.ProposedAssets;
        public LocalBattlePassGameplayProgress? BattlePassProgress => inner.BattlePassProgress;
        public void Commit()
        {
            CheckMainMissionPeriod(plan, clock.GetUtcNow().ToUnixTimeSeconds());
            inner.Commit();
            onCommitted?.Invoke();
        }
        public void Dispose() => inner.Dispose();
    }

    private async Task<Action?> ObserveClient110MainMissionAsync(MySqlWriteTransaction write, LocalAccountSnapshot account,
        LocalAccountSnapshot updated, LocalAssetsSnapshot before, LocalAssetsSnapshot next, LocalAssetsSnapshot materialized, LocalInventoryAction? inventoryAction,
        LocalBattlePassCombatProof? combat, CancellationToken token)
    {
        if (_mainMissionCatalog is not { } catalog || account.Selected is not { Level: >= 100 } character) return null;
        var events = new List<(Client110MainMissionGoal Goal, int Target, int Count, int MonsterType)>();
        if (inventoryAction == LocalInventoryAction.Disassemble)
        {
            var retained = LocalItemRules.All(next).Select(row => row.InstanceId).ToHashSet();
            int count = LocalItemRules.All(before).Count(row => row.Location == 0 &&
                row.Template.Kind is LocalItemKind.Weapon or LocalItemKind.Equipment && !retained.Contains(row.InstanceId));
            if (count > 0) events.Add((Client110MainMissionGoal.Disassemble, 0, count, -1));
        }

        if (combat?.BeforeRun.Definition is { } dungeon && catalog.ProperDungeons.Contains(checked((int)dungeon.Id)))
        {
            var classifications = combat.MainMissionKills(account, before, next, _mainMissionNamedMonster);
            if (classifications.Length == 1)
            {
                events.Add((Client110MainMissionGoal.ProperKill, checked((int)dungeon.Id), 1, classifications[0]));
            }
            else if (classifications.Length > 1)
            {
                Span<int> countsByType = stackalloc int[3];
                foreach (int cls in classifications)
                {
                    if ((uint)cls < 3u) countsByType[cls]++;
                    else events.Add((Client110MainMissionGoal.ProperKill, checked((int)dungeon.Id), 1, cls));
                }
                int targetDungeonId = checked((int)dungeon.Id);
                for (int cls = 0; cls < 3; cls++)
                {
                    if (countsByType[cls] > 0)
                        events.Add((Client110MainMissionGoal.ProperKill, targetDungeonId, countsByType[cls], cls));
                }
            }
        }

        if (!ReferenceEquals(before.Receipts, next.Receipts))
            foreach (var receipt in LocalReceiptChanges.NewReceipts(before, next))
            {
                if (receipt.Revision != 0 || !receipt.Key.StartsWith("dungeon-settlement:v1:", StringComparison.Ordinal)
                    || !receipt.Key.EndsWith(":result", StringComparison.Ordinal)) continue;
                var source = JsonSerializer.Deserialize<LocalDungeonSettlementReceiptInput>(receipt.Input);
                if (source is not null && source.Owner == account.OwnerGuid && source.Epoch == account.Epoch &&
                    source.CharacterId == character.Id &&
                    receipt.Key == $"dungeon-settlement:v1:{source.Owner:N}:{source.Epoch}:{source.CharacterId}:{source.RunId:N}:result"
                    && JsonSerializer.Deserialize<LocalDungeonSettlementReceiptResult>(receipt.Result) is not null)
                    events.Add((Client110MainMissionGoal.DungeonClear, checked((int)source.Dungeon), 1, -1));
            }
        if (events.Count == 0) return null;

        long now = _clock.GetUtcNow().ToUnixTimeSeconds();
        int day = Client110MainMissionRules.DayAt(now), week = Client110MainMissionRules.WeekAt(now);

        // Fast-path short-circuit: when the account's committed MainMission state is already cached for the
        // current day & week and all matching daily/weekly targets are already capped, skip both SELECT and UPDATE.
        if (GetCachedMainMission(account.Account)?.For(character.Id) is { } cachedChar
            && cachedChar.Day == day && cachedChar.Week == week && cachedChar.ResourceHash == catalog.ResourceHash)
        {
            var probe = cachedChar;
            foreach (var fact in events)
                probe = Client110MainMissionRules.Observe(probe, catalog, fact.Goal, fact.Target, fact.Count, fact.MonsterType);
            if (ReferenceEquals(probe, cachedChar))
                return null;
        }

        string key = MainMissionKey(account.Account);
        var stored = await ReadReturnValueAsync<MainMissionAccount>(write.Connection, write.Transaction, key, token)
            ?? MainMissionAccount.Empty;
        var previous = stored.For(character.Id);
        var state = previous;
        if (state?.Day != day || state?.Week != week || state.ResourceHash != catalog.ResourceHash)
        {
            uint accountFame = state?.Week == week ? state.AccountFame
                : await ReadMainMissionAccountFameAsync(write.Connection, write.Transaction, updated, token);
            uint fame = catalog.Fame(updated, materialized, state?.Day != day);
            uint seed = checked((uint)System.Security.Cryptography.RandomNumberGenerator.GetInt32(1, 999_999_999));
            state = Client110MainMissionRules.Refresh(state, catalog, character.Level, fame, now, seed, accountFame,
                updated.Selected!.Gameplay.Guild is not null);
        }
        foreach (var fact in events)
            state = Client110MainMissionRules.Observe(state, catalog, fact.Goal, fact.Target, fact.Count, fact.MonsterType);
        var nextAccountState = ReferenceEquals(state, previous) || state is null ? stored : stored.With(character.Id, state);
        if (!ReferenceEquals(state, previous))
            await SaveReturnValueAsync(write, key, nextAccountState, token);
        string accountName = account.Account;
        return () => RememberMainMission(accountName, nextAccountState);
    }

    private static string MainMissionKey(string account) => "client110-main-mission:v1:" + account;
}
