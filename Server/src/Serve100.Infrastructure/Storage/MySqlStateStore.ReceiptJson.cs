using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MySqlConnector;
using Serve100.Game;

namespace Serve100.Infrastructure.Storage;

internal sealed partial class MySqlStateStore
{
    internal const int ReceiptJsonCacheLimit = 256 * 1024 * 1024;
    internal const int ReceiptJsonCacheEntryLimit = 96;
    private const int ReceiptDocumentOverhead = 128;
    private readonly ReceiptJsonMemoCache _receiptJson = new(ReceiptJsonCacheLimit, ReceiptJsonCacheEntryLimit);

    // Values belong to the original immutable owner snapshot. Generation is a
    // database-maintained seal, never an application advanced version. Physical
    // documents are not retained by normal reads or appends.
    internal sealed record ReceiptJson(long CharacterId, int Length, int ChunkCount, string Digest,
        ImmutableDictionary<string, LocalRewardReceipt> Values,
        ImmutableArray<ReadOnlyMemory<byte>> Segments, int RetainedBytes) : ILocalReceiptStoreSnapshot
    {
        internal ImmutableArray<byte> Generation { get; init; } = [];
        internal ImmutableArray<byte> PrefixGeneration { get; init; } = [];
        internal ImmutableArray<byte> TailGeneration { get; init; } = [];
        internal ImmutableArray<ImmutableArray<byte>> SegmentDigests { get; init; } = [];
        ImmutableDictionary<string, LocalRewardReceipt> ILocalReceiptStoreSnapshot.Receipts => Values;
    }

    internal async Task<(ImmutableDictionary<string, LocalRewardReceipt> Values, ReceiptJson? Memo)> ReadReceiptJsonAsync(
        MySqlConnection db, MySqlTransaction tx, long characterId, CancellationToken token, ReceiptJson? expected = null,
        bool fingerprintCache = true, ReceiptJson? candidate = null)
    {
        if (expected is not null && expected.CharacterId != characterId || candidate is not null && candidate.CharacterId != characterId)
            throw new InvalidDataException("Receipt append expectation belongs to a different character.");
        var cached = expected ?? candidate ?? _receiptJson.Get(characterId);
        var seal = await ReadReceiptSealAsync(db, tx, characterId, token);
        var generation = seal.Generation;
        if ((fingerprintCache || expected is not null) && cached is not null && generation.AsSpan().SequenceEqual(cached.Generation.AsSpan()))
        {
            _receiptJson.Put(cached);
            return (cached.Values, cached);
        }
        if (expected is not null)
            throw new InvalidDataException("Stored receipt bytes differ from the authorized append.");
        if (fingerprintCache && cached is not null && cached.PrefixGeneration.Length == SHA256.HashSizeInBytes &&
            seal.Prefix.AsSpan().SequenceEqual(cached.PrefixGeneration.AsSpan()))
        {
            var suffix = await ReadReceiptSuffixAsync(db, tx, cached, seal, token);
            if (suffix is not null)
            {
                _receiptJson.Put(suffix);
                return (suffix.Values, suffix);
            }
        }

        // These ordinary reads retain the caller's consistent-snapshot semantics.
        // A second generation read additionally detects a ReadCommitted change
        // between statements. The write fence below always uses a current lock.
        long started = Stopwatch.GetTimestamp();
        using var query = db.CreateCommand();
        query.Transaction = tx;
        query.CommandText = "SELECT receipts_json FROM local_character_receipts WHERE character_id=@id;" +
            "SELECT receipts_json,append_no,insert_generation FROM local_character_receipt_appends WHERE character_id=@id ORDER BY append_no;" +
            ReceiptDigestProjectionSql;
        query.Parameters.AddWithValue("@id", characterId);
        await using var rows = await query.ExecuteReaderAsync(token);
        if (!await rows.ReadAsync(token)) throw new LocalEntryLeaseException();
        byte[] baseDocument = rows.GetFieldValue<byte[]>(0);
        var builder = ReadReceiptValues(baseDocument, token).ToBuilder();
        int length = baseDocument.Length;
        string digest = AppendReceiptDigest(EmptyReceiptDigest, baseDocument);
        if (await rows.ReadAsync(token)) throw new InvalidDataException("Receipt base is not unique.");
        if (!await rows.NextResultAsync(token)) throw new InvalidDataException("Receipt append result is absent.");
        int count = 0;
        ImmutableArray<byte> tail = [];
        while (await rows.ReadAsync(token))
        {
            token.ThrowIfCancellationRequested();
            if (rows.GetInt32(1) != checked(++count))
                throw new InvalidDataException("Receipt append sequence is incomplete.");
            byte[] document = rows.GetFieldValue<byte[]>(0);
            tail = ReadReceiptToken(rows, 2);
            AppendReceiptValues(builder, document, token);
            length = checked(length + document.Length);
            digest = AppendReceiptDigest(digest, document);
        }
        var values = builder.ToImmutable();
        if (!await rows.NextResultAsync(token) || !await rows.ReadAsync(token) ||
            !generation.AsSpan().SequenceEqual(rows.GetFieldValue<byte[]>(0)))
            throw new LocalEntryLeaseException();
        var memo = NewReceiptMemo(characterId, values, length, count, digest, generation, seal.Prefix, tail);
        _receiptJson.Put(memo);
        _factory.ObserveSlow("receipt_load", started, (characterId, count, length),
            static s => $"char={s.characterId} blocks={s.count} bytes={s.length}");
        return (values, memo);
    }

    private static ReceiptJson NewReceiptMemo(long characterId, ImmutableDictionary<string, LocalRewardReceipt> values,
        int length, int count, string digest, ImmutableArray<byte> generation,
        ImmutableArray<byte> prefix = default, ImmutableArray<byte> tail = default)
    {
        // Conservatively charge the source length even though only parsed values
        // remain. Oversized histories stay usable through their owner snapshot;
        // the shared LRU never retains them or grows past its existing bound.
        long retained = (long)length + (long)ReceiptDocumentOverhead * (count + 1);
        return new(characterId, length, count, digest, values, [], retained <= ReceiptJsonCacheLimit ? (int)retained : 0)
            { Generation = generation, PrefixGeneration = prefix.IsDefault ? [] : prefix, TailGeneration = tail.IsDefault ? [] : tail };
    }

    private readonly record struct ReceiptSeal(ImmutableArray<byte> Generation, ImmutableArray<byte> Prefix);

    private static ImmutableArray<byte> ReadReceiptToken(MySqlDataReader rows, int ordinal)
    {
        byte[] bytes = rows.GetFieldValue<byte[]>(ordinal);
        if (bytes.Length != SHA256.HashSizeInBytes) throw new LocalEntryLeaseException();
        return ImmutableArray.CreateRange(bytes);
    }

    private static async Task<ReceiptSeal> ReadReceiptSealAsync(MySqlConnection db, MySqlTransaction tx,
        long characterId, CancellationToken token)
    {
        using var query = db.CreateCommand();
        query.Transaction = tx;
        query.CommandText = ReceiptDigestProjectionSql;
        query.Parameters.AddWithValue("@id", characterId);
        await using var rows = await query.ExecuteReaderAsync(token);
        if (!await rows.ReadAsync(token)) throw new LocalEntryLeaseException();
        var seal = new ReceiptSeal(ReadReceiptToken(rows, 0), ReadReceiptToken(rows, 1));
        if (await rows.ReadAsync(token)) throw new InvalidDataException("Receipt generation is not unique.");
        return seal;
    }

    private static async Task<ReceiptJson?> ReadReceiptSuffixAsync(MySqlConnection db, MySqlTransaction tx,
        ReceiptJson before, ReceiptSeal seal, CancellationToken token)
    {
        using var query = db.CreateCommand();
        query.Transaction = tx;
        // A prefix seal detects edits/removals. The DB-created boundary token
        // also detects append numbers reused after an uncommitted memo rolled
        // back, even when the replacement last document is byte-identical.
        query.CommandText = "SELECT insert_generation FROM local_character_receipt_appends WHERE character_id=@id AND append_no=@number;" +
            "SELECT receipts_json,append_no,insert_generation FROM local_character_receipt_appends WHERE character_id=@id AND append_no>@number ORDER BY append_no;" +
            ReceiptDigestProjectionSql;
        query.Parameters.AddWithValue("@id", before.CharacterId);
        query.Parameters.AddWithValue("@number", before.ChunkCount);
        await using var rows = await query.ExecuteReaderAsync(token);
        bool boundary = await rows.ReadAsync(token);
        if (before.ChunkCount == 0 ? boundary : !boundary || before.TailGeneration.Length != SHA256.HashSizeInBytes ||
            !rows.GetFieldValue<byte[]>(0).AsSpan().SequenceEqual(before.TailGeneration.AsSpan())) return null;
        if (boundary && await rows.ReadAsync(token)) throw new InvalidDataException("Receipt boundary is not unique.");
        if (!await rows.NextResultAsync(token)) throw new InvalidDataException("Receipt suffix result is absent.");
        var builder = before.Values.ToBuilder();
        int count = before.ChunkCount, length = before.Length;
        string digest = before.Digest;
        var tail = before.TailGeneration;
        while (await rows.ReadAsync(token))
        {
            token.ThrowIfCancellationRequested();
            if (rows.GetInt32(1) != checked(++count)) throw new InvalidDataException("Receipt append sequence is incomplete.");
            byte[] document = rows.GetFieldValue<byte[]>(0);
            tail = ReadReceiptToken(rows, 2);
            AppendReceiptValues(builder, document, token);
            length = checked(length + document.Length);
            digest = AppendReceiptDigest(digest, document);
        }
        if (!await rows.NextResultAsync(token) || !await rows.ReadAsync(token) ||
            !seal.Generation.AsSpan().SequenceEqual(rows.GetFieldValue<byte[]>(0))) throw new LocalEntryLeaseException();
        // A newer memo may have come from an old transaction's abandoned
        // append, or another reader may now observe an older RR snapshot.
        if (count == before.ChunkCount) return null;
        return NewReceiptMemo(before.CharacterId, builder.ToImmutable(), length, count, digest, seal.Generation, seal.Prefix, tail);
    }

    private static readonly string EmptyReceiptDigest = Convert.ToHexStringLower(SHA256.HashData("S9A1-ReceiptDocuments-v2\0"u8));

    private static string AppendReceiptDigest(string previous, ReadOnlySpan<byte> document)
    {
        Span<byte> encoded = stackalloc byte[SHA256.HashSizeInBytes * 2 + sizeof(long)];
        Convert.FromHexString(previous, encoded[..SHA256.HashSizeInBytes], out _, out _);
        BinaryPrimitives.WriteInt64LittleEndian(encoded.Slice(SHA256.HashSizeInBytes, sizeof(long)), document.Length);
        SHA256.HashData(document, encoded[(SHA256.HashSizeInBytes + sizeof(long))..]);
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(encoded, digest);
        return Convert.ToHexStringLower(digest);
    }

    private static ImmutableDictionary<string, LocalRewardReceipt> ReadReceiptValues(ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        ImmutableDictionary<string, LocalRewardReceipt> values;
        try
        {
            _ = StrictUtf8.GetCharCount(bytes.Span);
            // Historical base documents retain their legacy duplicate-property
            // interpretation and unknown fields; only append batches are strict.
            values = JsonSerializer.Deserialize<ImmutableDictionary<string, LocalRewardReceipt>>(bytes.Span)
                ?? throw new InvalidDataException("Saved reward receipts are absent.");
        }
        catch (Exception error) when (error is JsonException or DecoderFallbackException)
        {
            throw new InvalidDataException("Saved reward receipts are not valid UTF-8 JSON.", error);
        }
        foreach (var pair in values)
        {
            token.ThrowIfCancellationRequested();
            ValidateReceiptRecord(pair.Key, pair.Value);
        }
        return values;
    }

    internal static ImmutableDictionary<string, LocalRewardReceipt> ReadAppendReceiptValues(byte[] bytes, CancellationToken token)
    {
        var builder = ImmutableDictionary.CreateBuilder<string, LocalRewardReceipt>(StringComparer.Ordinal);
        AppendReceiptValues(builder, bytes, token);
        return builder.ToImmutable();
    }

    // This builder is private to a single read. A parse error discards it before publication.
    private static void AppendReceiptValues(ImmutableDictionary<string, LocalRewardReceipt>.Builder builder,
        byte[] bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int previousCount = builder.Count;
        try
        {
            _ = StrictUtf8.GetCharCount(bytes);
            var reader = new Utf8JsonReader(bytes);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                throw new InvalidDataException("Receipt append must be an object.");

            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    if (reader.Read())
                        throw new InvalidDataException("Receipt append has trailing data.");
                    if (builder.Count == previousCount)
                        throw new InvalidDataException("Receipt append is empty.");
                    return;
                }

                if (reader.TokenType != JsonTokenType.PropertyName)
                    throw new InvalidDataException("Receipt append is malformed.");

                string outerKey = reader.GetString()!;
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                    throw new InvalidDataException("Receipt append has a malformed receipt.");

                uint seenFields = 0;
                HashSet<string>? extraFields = null;
                string? key = null, input = null, result = null;
                long revision = 0;
                ImmutableArray<LocalAssetGrantResult> grants = [];
                ImmutableArray<LocalSpecialAsset> specialGrants = default;

                while (reader.Read())
                {
                    token.ThrowIfCancellationRequested();
                    if (reader.TokenType == JsonTokenType.EndObject)
                        break;
                    if (reader.TokenType != JsonTokenType.PropertyName)
                        throw new InvalidDataException("Receipt append record is malformed.");

                    if (reader.ValueTextEquals("Key"u8))
                    {
                        if ((seenFields & 1u) != 0) throw new InvalidDataException("Receipt append has a duplicate receipt field.");
                        seenFields |= 1u;
                        if (!reader.Read() || reader.TokenType is not (JsonTokenType.String or JsonTokenType.Null))
                            throw new InvalidDataException("Receipt Key must be a string.");
                        // Validate the redundant JSON key without retaining a second copy of the string.
                        if (reader.TokenType != JsonTokenType.String || !reader.ValueTextEquals(outerKey))
                            throw new InvalidDataException("Receipt key differs from the history entry.");
                        key = outerKey;
                    }
                    else if (reader.ValueTextEquals("Input"u8))
                    {
                        if ((seenFields & 2u) != 0) throw new InvalidDataException("Receipt append has a duplicate receipt field.");
                        seenFields |= 2u;
                        if (!reader.Read() || reader.TokenType is not (JsonTokenType.String or JsonTokenType.Null))
                            throw new InvalidDataException("Receipt Input must be a string.");
                        input = reader.GetString();
                    }
                    else if (reader.ValueTextEquals("Result"u8))
                    {
                        if ((seenFields & 4u) != 0) throw new InvalidDataException("Receipt append has a duplicate receipt field.");
                        seenFields |= 4u;
                        if (!reader.Read() || reader.TokenType is not (JsonTokenType.String or JsonTokenType.Null))
                            throw new InvalidDataException("Receipt Result must be a string.");
                        result = reader.GetString();
                    }
                    else if (reader.ValueTextEquals("Revision"u8))
                    {
                        if ((seenFields & 8u) != 0) throw new InvalidDataException("Receipt append has a duplicate receipt field.");
                        seenFields |= 8u;
                        if (!reader.Read() || reader.TokenType != JsonTokenType.Number || !reader.TryGetInt64(out revision))
                            throw new InvalidDataException("Receipt Revision must be a 64-bit integer.");
                    }
                    else if (reader.ValueTextEquals("Grants"u8))
                    {
                        if ((seenFields & 16u) != 0) throw new InvalidDataException("Receipt append has a duplicate receipt field.");
                        seenFields |= 16u;
                        if (!reader.Read())
                            throw new InvalidDataException("Receipt Grants value is absent.");
                        if (reader.TokenType == JsonTokenType.Null)
                        {
                            grants = default;
                        }
                        else if (reader.TokenType == JsonTokenType.StartArray)
                        {
                            var probe = reader;
                            if (probe.Read() && probe.TokenType == JsonTokenType.EndArray)
                            {
                                reader = probe;
                                grants = [];
                            }
                            else
                            {
                                grants = JsonSerializer.Deserialize<ImmutableArray<LocalAssetGrantResult>>(ref reader);
                            }
                        }
                        else
                        {
                            throw new InvalidDataException("Receipt Grants must be an array.");
                        }
                    }
                    else if (reader.ValueTextEquals("SpecialGrants"u8))
                    {
                        if ((seenFields & 32u) != 0) throw new InvalidDataException("Receipt append has a duplicate receipt field.");
                        seenFields |= 32u;
                        if (!reader.Read())
                            throw new InvalidDataException("Receipt SpecialGrants value is absent.");
                        if (reader.TokenType == JsonTokenType.Null)
                            specialGrants = default;
                        else if (reader.TokenType == JsonTokenType.StartArray)
                            specialGrants = JsonSerializer.Deserialize<ImmutableArray<LocalSpecialAsset>>(ref reader);
                        else
                            throw new InvalidDataException("Receipt SpecialGrants must be an array.");
                    }
                    else
                    {
                        string extraName = reader.GetString()!;
                        extraFields ??= new HashSet<string>(StringComparer.Ordinal);
                        if (!extraFields.Add(extraName) || !reader.Read())
                            throw new InvalidDataException("Receipt append has a duplicate receipt field.");
                        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                            reader.Skip();
                    }
                }

                if (reader.TokenType != JsonTokenType.EndObject)
                    throw new InvalidDataException("Receipt append record is incomplete.");

                var receipt = new LocalRewardReceipt(key!, input!, result!, revision)
                {
                    Grants = grants,
                    SpecialGrants = specialGrants
                };
                ValidateReceiptRecord(outerKey, receipt);
                if (!builder.TryAdd(outerKey, receipt))
                    throw new InvalidDataException("Receipt append has a duplicate key or overwrites permanent history.");
            }

            throw new InvalidDataException("Receipt append is incomplete.");
        }
        catch (Exception error) when (error is JsonException or DecoderFallbackException)
        {
            throw new InvalidDataException("Receipt append is not valid UTF-8 JSON.", error);
        }
    }

    internal async Task<ReceiptJson?> SaveReceiptJsonAsync(MySqlConnection db, MySqlTransaction tx, long characterId,
        ImmutableDictionary<string, LocalRewardReceipt> values, ReceiptJson? before, CancellationToken token,
        ImmutableArray<LocalRewardReceipt>? validatedAdditions = null, bool receiptGenerationLocked = false)
    {
        if (before is not null && before.CharacterId != characterId)
            throw new InvalidDataException("Receipt append source belongs to a different character.");
        before ??= (await ReadReceiptJsonAsync(db, tx, characterId, token)).Memo
            ?? throw new InvalidDataException("Saved reward receipt bytes are absent.");
        var additions = new SortedDictionary<string, LocalRewardReceipt>(StringComparer.Ordinal);
        if (validatedAdditions is { } approved)
        {
            if (approved.IsDefault || values.Count != checked(before.Values.Count + approved.Length))
                throw new InvalidDataException("Receipt delta count differs from its validated snapshot.");
            foreach (var receipt in approved)
            {
                if (receipt is null) throw new InvalidDataException("Receipt delta contains an absent record.");
                ValidateReceiptRecord(receipt.Key, receipt);
                if (before.Values.ContainsKey(receipt.Key) || !values.TryGetValue(receipt.Key, out var target) ||
                    !LocalItemRules.SameReceipt(receipt, target) || !additions.TryAdd(receipt.Key, receipt))
                    throw new InvalidDataException("Receipt delta differs from its validated snapshot.");
            }
        }
        else
        {
            foreach (var pair in before.Values)
            {
                token.ThrowIfCancellationRequested();
                if (!values.TryGetValue(pair.Key, out var receipt) || receipt is null || !LocalItemRules.SameReceipt(pair.Value, receipt))
                    throw new InvalidDataException("A permanent reward receipt cannot be removed or overwritten.");
            }
            foreach (var pair in values)
            {
                token.ThrowIfCancellationRequested();
                if (before.Values.ContainsKey(pair.Key)) continue;
                ValidateReceiptRecord(pair.Key, pair.Value);
                additions.Add(pair.Key, pair.Value);
            }
        }
        if (additions.Count == 0) return null;
        byte[] encoded = JsonSerializer.SerializeToUtf8Bytes(additions);
        ImmutableArray<byte> currentGeneration;
        if (receiptGenerationLocked && before.Generation.Length == SHA256.HashSizeInBytes)
        {
            currentGeneration = before.Generation;
        }
        else
        {
            currentGeneration = await ReadReceiptGenerationAsync(db, tx, characterId, true, token);
            if (!currentGeneration.AsSpan().SequenceEqual(before.Generation.AsSpan())) throw new LocalEntryLeaseException();
        }
        int nextNumber = checked(before.ChunkCount + 1);
        // The locked generation authorizes the append. Return the actual row
        // and new seal in the same request so a trigger change still aborts
        // preparation before any receipt or gameplay facts can be published.
        using var append = db.CreateCommand();
        append.Transaction = tx;
        append.CommandText = (_fastRuntimePath
            ? """
                INSERT INTO local_character_receipt_appends(character_id,append_no,receipts_json) VALUES(@id,@number,@json);
                SELECT UNHEX(SHA2(receipts_json,256)),insert_generation FROM local_character_receipt_appends WHERE character_id=@id AND append_no=@number FOR UPDATE;
                """
            : """
                INSERT INTO local_character_receipt_appends(character_id,append_no,receipts_json) VALUES(@id,@number,@json);
                SELECT receipts_json,insert_generation FROM local_character_receipt_appends WHERE character_id=@id AND append_no=@number FOR UPDATE;
                """) + ReceiptDigestProjection(true);
        append.Parameters.AddWithValue("@id", characterId);
        append.Parameters.AddWithValue("@number", nextNumber);
        append.Parameters.Add("@json", MySqlDbType.LongBlob).Value = encoded;
        await using var rows = await append.ExecuteReaderAsync(token);
        if (rows.RecordsAffected != 1) throw new LocalEntryLeaseException();
        if (!await rows.ReadAsync(token))
            throw new InvalidDataException("Stored receipt block differs from the authorized append.");
        if (_fastRuntimePath)
        {
            byte[] expectedHash = SHA256.HashData(encoded);
            if (!expectedHash.AsSpan().SequenceEqual(rows.GetFieldValue<byte[]>(0)))
                throw new InvalidDataException("Stored receipt block differs from the authorized append.");
        }
        else if (!encoded.AsSpan().SequenceEqual(rows.GetFieldValue<byte[]>(0)))
        {
            throw new InvalidDataException("Stored receipt block differs from the authorized append.");
        }
        var tailGeneration = ReadReceiptToken(rows, 1);
        if (!_fastRuntimePath)
        {
            var roundtrip = ReadAppendReceiptValues(encoded, token);
            foreach (var pair in additions)
                if (!roundtrip.TryGetValue(pair.Key, out var receipt) || !LocalItemRules.SameReceipt(pair.Value, receipt))
                    throw new InvalidDataException("Receipt append did not round-trip exactly.");
        }
        if (!await rows.NextResultAsync(token) || !await rows.ReadAsync(token)) throw new LocalEntryLeaseException();
        var nextGeneration = ImmutableArray.CreateRange(rows.GetFieldValue<byte[]>(0));
        var prefixGeneration = ReadReceiptToken(rows, 1);
        if (!prefixGeneration.AsSpan().SequenceEqual(before.PrefixGeneration.AsSpan()))
            throw new InvalidDataException("Receipt append changed its previously authorized history.");
        if (nextGeneration.Length != SHA256.HashSizeInBytes || nextGeneration.AsSpan().SequenceEqual(currentGeneration.AsSpan()))
            throw new InvalidDataException("Receipt append did not invalidate its database generation.");
        return NewReceiptMemo(characterId, values, checked(before.Length + encoded.Length), nextNumber,
            AppendReceiptDigest(before.Digest, encoded), nextGeneration, prefixGeneration, tailGeneration);
    }

    // Kept as the common projection entry point so batched gameplay reads and
    // standalone reads consume exactly the same constant-size seal result.
    private static readonly string ReceiptDigestProjectionSql = ReceiptDigestProjection(false);

    private static string ReceiptDigestProjection(bool lockRows) =>
        "SELECT receipt_generation,prefix_generation FROM local_character_receipt_generations WHERE character_id=@id" + (lockRows ? " FOR UPDATE" : "");

    private static async Task<ImmutableArray<byte>> ReadReceiptGenerationAsync(MySqlConnection db, MySqlTransaction tx,
        long characterId, bool lockRows, CancellationToken token)
    {
        using var query = db.CreateCommand();
        query.Transaction = tx;
        query.CommandText = ReceiptDigestProjection(lockRows);
        query.Parameters.AddWithValue("@id", characterId);
        object? raw = await query.ExecuteScalarAsync(token);
        if (raw is not byte[] { Length: SHA256.HashSizeInBytes } bytes) throw new LocalEntryLeaseException();
        return ImmutableArray.CreateRange(bytes);
    }

    private static async Task<bool> ReceiptDocumentResultsMatchAsync(MySqlDataReader rows, ReceiptJson before, CancellationToken token)
    {
        bool matches = await rows.ReadAsync(token) && before.Generation.Length == SHA256.HashSizeInBytes &&
            rows.GetFieldValue<byte[]>(0).AsSpan().SequenceEqual(before.Generation.AsSpan());
        if (await rows.ReadAsync(token)) throw new InvalidDataException("Receipt generation is not unique.");
        return matches;
    }

    private static void ValidateReceiptRecord(string key, LocalRewardReceipt? receipt)
    {
        if (string.IsNullOrWhiteSpace(key) || receipt is null || receipt.Key != key ||
            receipt.Input is null || receipt.Result is null || receipt.Grants.IsDefault || receipt.Grants.Any(grant => grant is null))
            throw new InvalidDataException("Saved reward receipt is absent or malformed.");
    }
}
