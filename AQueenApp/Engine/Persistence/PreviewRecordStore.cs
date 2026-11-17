using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AQueen.Types.Configurations;
using AQueen.Types.Ids;
using AQueen.Types.Preview;
using AQueen.Types.Serialization;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.Persistence;

// ADR-0025 AD-2 (AB#915): runs/previews/<previewId>/record.jsonl, one signed line per event.
// Signed by the ledger signer, so it shares the ledger key and its fail-closed key resolution
// (no key: every create, append and read throws, as RunStore's signed writes and reads do).
// The chain starts at a keyed genesis of the preview id, and each line's mac covers the frame
// "aqueen-preview-v1\n<previewId>\n<seq>\n<prevMac length>:<prevMac>\n" plus the line without its
// mac. The domain labels keep a preview mac from ever equalling a ledger or ship link (prevHash
// || JSON), a run genesis, a journal mac, an outcome signature or the light-lane sample MAC.
// A line must also be byte-for-byte the form the host writes, so an edit that leaves the parsed
// values alone still fails, and a blank line anywhere is Tampered. Torn writes are handled as the signed journal handles them: a final
// segment with no terminating newline that is not JSON is a torn write, reported as Truncated.
public sealed class PreviewRecordStore : IPreviewRecordStore
{
    public const string PreviewsDirectoryName = "previews";

    public const string RecordFileName = "record.jsonl";

    // A real record is a handful of drafts; anything past this is not one the host wrote.
    internal const int MaxRecordBytes = 8 * 1024 * 1024;

    private const string GenesisDomain = "aqueen-preview-genesis-v1";

    private const string LineDomain = "aqueen-preview-v1";

    private const string InvalidIdDetail = "The preview id is not a host-generated id.";

    private const string Crockford = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly string _previewsRoot;
    private readonly ILedgerChainSigner _signer;
    private readonly IOptions<PreviewRecordOptions> _options;
    private readonly TimeProvider _time;
    private readonly ILogger<PreviewRecordStore> _logger;

    // One gate per preview in use, removed when its last user leaves, so ids never accumulate.
    private readonly Dictionary<Ulid, PreviewGate> _gates = [];
    private readonly Lock _gatesLock = new();

    public PreviewRecordStore(
        string runsRoot,
        ILedgerChainSigner signer,
        IOptions<PreviewRecordOptions> options,
        TimeProvider time,
        ILogger<PreviewRecordStore> logger)
    {
        ArgumentException.ThrowIfNullOrEmpty(runsRoot);
        ArgumentNullException.ThrowIfNull(signer);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _previewsRoot = Path.Combine(runsRoot, PreviewsDirectoryName);
        _signer = signer;
        _options = options;
        _time = time;
        _logger = logger;
    }

    public async Task<PreviewRecordHead> CreateAsync(string projectDir, string baselineFingerprint, CancellationToken ct)
    {
        var created = new PreviewEvent.Created(projectDir, baselineFingerprint);
        var now = _time.GetUtcNow();
        var previewId = Ulid.New(now);
        var genesis = await GenesisAsync(previewId, ct).ConfigureAwait(false);
        var line = await SignAsync(new PreviewRecordLine(previewId, 1, now, created, genesis, null), ct).ConfigureAwait(false);
        var bytes = Utf8NoBom.GetBytes(JsonSerializer.Serialize(line, AQueenJson.Options) + "\n");

        Directory.CreateDirectory(Path.Combine(_previewsRoot, previewId.Value));
        var stream = new FileStream(RecordPath(previewId), FileMode.CreateNew, FileAccess.Write, FileShare.Read, bufferSize: 4096, useAsync: true);
        await using (stream.ConfigureAwait(false))
        {
            await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        return new PreviewRecordHead(previewId, line.Seq, line.Mac);
    }

    public async Task<PreviewAppendResult> AppendAsync(Ulid previewId, string expectedHead, PreviewEvent previewEvent, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(expectedHead);
        ArgumentNullException.ThrowIfNull(previewEvent);
        if (previewEvent is PreviewEvent.Created)
        {
            throw new ArgumentException("A preview record's Created event is written only when the record is created.", nameof(previewEvent));
        }

        if (!IsHostId(previewId))
        {
            return PreviewAppendResult.Fail(PreviewRecordFailure.InvalidId, InvalidIdDetail);
        }

        return await WithGateAsync(previewId, () => AppendLockedAsync(previewId, expectedHead, previewEvent, ct), ct).ConfigureAwait(false);
    }

    public async Task<PreviewReadResult> ReadAsync(Ulid previewId, CancellationToken ct)
    {
        if (!IsHostId(previewId))
        {
            return PreviewReadResult.Fail(PreviewRecordFailure.InvalidId, InvalidIdDetail);
        }

        var read = await WithGateAsync(previewId, () => ReadVerifiedAsync(previewId, ct), ct).ConfigureAwait(false);
        return read.Result;
    }

    public async Task<IReadOnlyList<Ulid>> ExpireAsync(DateTimeOffset now, CancellationToken ct)
    {
        var expired = new List<Ulid>();
        if (!Directory.Exists(_previewsRoot))
        {
            return expired;
        }

        var retention = _options.Value.Retention;
        foreach (var dir in Directory.EnumerateDirectories(_previewsRoot).ToList())
        {
            ct.ThrowIfCancellationRequested();
            var previewId = new Ulid(Path.GetFileName(dir));
            if (!IsHostId(previewId) || !TryIdTime(previewId, out var createdAt) || now - createdAt <= retention)
            {
                continue;
            }

            if (await WithGateAsync(previewId, () => Task.FromResult(TryDelete(previewId, dir)), ct).ConfigureAwait(false))
            {
                expired.Add(previewId);
            }
        }

        return expired;
    }

    // A canonical ULID as Ulid.New writes it: 26 upper-case Crockford characters, a 48-bit time,
    // not the empty id. Nothing else names a directory, so no caller can choose a path segment.
    internal static bool IsHostId(Ulid previewId)
        => previewId.Value is { Length: Ulid.Length } value
            && Ulid.TryParse(value, out var parsed)
            && string.Equals(parsed.Value, value, StringComparison.Ordinal)
            && value[0] <= '7'
            && previewId != Ulid.Empty;

    private string RecordPath(Ulid previewId) => Path.Combine(_previewsRoot, previewId.Value, RecordFileName);

    private async Task<PreviewAppendResult> AppendLockedAsync(Ulid previewId, string expectedHead, PreviewEvent previewEvent, CancellationToken ct)
    {
        var read = await ReadVerifiedAsync(previewId, ct).ConfigureAwait(false);
        if (!read.Result.Verified)
        {
            return PreviewAppendResult.Fail(read.Result.Failure, read.Result.Detail);
        }

        var record = read.Result.Record;
        if (!string.Equals(record.Head, expectedHead, StringComparison.Ordinal))
        {
            return PreviewAppendResult.Fail(
                PreviewRecordFailure.HeadMoved, $"Preview {previewId.Value} has moved on since that head; read it again.");
        }

        var line = await SignAsync(
            new PreviewRecordLine(previewId, record.Entries[^1].Seq + 1, _time.GetUtcNow(), previewEvent, record.Head, null), ct).ConfigureAwait(false);
        var bytes = Utf8NoBom.GetBytes((read.NeedsNewline ? "\n" : string.Empty) + JsonSerializer.Serialize(line, AQueenJson.Options) + "\n");
        if (read.Length + bytes.Length > MaxRecordBytes)
        {
            throw new InvalidOperationException($"Preview {previewId.Value} would grow past {MaxRecordBytes} bytes; it is not appended to.");
        }

        FileStream stream;
        try
        {
            stream = new FileStream(RecordPath(previewId), FileMode.Open, FileAccess.Write, FileShare.Read, bufferSize: 4096, useAsync: true);
        }
        catch (IOException ex) when (IsSharingViolation(ex))
        {
            return PreviewAppendResult.Fail(
                PreviewRecordFailure.HeadMoved, $"Preview {previewId.Value} is being appended to by another writer; read it again.");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return PreviewAppendResult.Fail(PreviewRecordFailure.Missing, $"Preview {previewId.Value} was removed while it was being appended to.");
        }

        await using (stream.ConfigureAwait(false))
        {
            if (stream.Length != read.Length)
            {
                return PreviewAppendResult.Fail(
                    PreviewRecordFailure.HeadMoved, $"Preview {previewId.Value} changed on disk while it was being appended to; read it again.");
            }

            stream.Seek(0, SeekOrigin.End);
            await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        return PreviewAppendResult.Ok(new PreviewRecordHead(previewId, line.Seq, line.Mac));
    }

    // Every line must be a line of THIS preview (another preview's or a run's line is a foreign
    // chain), seq must run 1, 2, 3, ..., prevMac must be the previous line's mac (the genesis
    // first), Created must be the first event and only the first, the line must be exactly the
    // bytes the host writes, and its mac must verify. A newline-terminated line that is not a
    // preview line, or an unterminated one that is JSON but does not verify, was not torn.
    private async Task<VerifiedRead> ReadVerifiedAsync(Ulid previewId, CancellationToken ct)
    {
        var path = RecordPath(previewId);
        byte[] bytes;
        try
        {
            // Shares with a writer in another process, as RunStore's reads do: reading a record
            // that is being appended to is a read, not an IOException.
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 4096, useAsync: true);
            await using (stream.ConfigureAwait(false))
            {
                var length = stream.Length;
                if (length > MaxRecordBytes)
                {
                    return Failed(PreviewRecordFailure.Tampered, $"Preview {previewId.Value} is larger than any record the host writes.");
                }

                bytes = new byte[length];
                await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Failed(PreviewRecordFailure.Missing, $"Preview {previewId.Value} has no record.");
        }
        catch (EndOfStreamException)
        {
            return Failed(PreviewRecordFailure.Tampered, $"Preview {previewId.Value} shrank while it was being read, which the host never does.");
        }

        var expectedPrev = await GenesisAsync(previewId, ct).ConfigureAwait(false);
        var entries = new List<PreviewRecordEntry>();
        var needsNewline = false;
        var lineNumber = 0;
        for (var start = 0; start < bytes.Length;)
        {
            var newline = Array.IndexOf(bytes, (byte)'\n', start);
            var terminated = newline >= 0;
            var end = terminated ? newline : bytes.Length;
            var next = terminated ? newline + 1 : bytes.Length;
            var segment = new ReadOnlyMemory<byte>(bytes, start, end - start);
            lineNumber++;
            if (IsBlank(segment.Span))
            {
                // The host never writes a blank line, and an append onto a blank, unterminated
                // tail would write a line that never verifies again.
                return Failed(PreviewRecordFailure.Tampered, $"Line {lineNumber} of preview {previewId.Value} is blank, which the host never writes.");
            }

            PreviewRecordLine line;
            try
            {
                line = JsonSerializer.Deserialize<PreviewRecordLine>(segment.Span, AQueenJson.Options);
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException or FormatException or InvalidOperationException)
            {
                return terminated
                    ? Failed(PreviewRecordFailure.Tampered, $"Line {lineNumber} of preview {previewId.Value} is not a preview record line.")
                    : Failed(PreviewRecordFailure.Truncated, $"Line {lineNumber} of preview {previewId.Value} is a torn final write.");
            }

            if (line is null || line.PreviewId.Value is null || !line.PreviewId.Equals(previewId))
            {
                return Failed(
                    PreviewRecordFailure.ForeignChain,
                    line?.PreviewId.Value is { } other
                        ? $"Line {lineNumber} of preview {previewId.Value} belongs to preview {other}."
                        : $"Line {lineNumber} of preview {previewId.Value} is not a preview record line (another chain's line).");
            }

            var detail = BrokenLink(line, entries.Count, expectedPrev, segment.Span);
            if (detail is null)
            {
                var mac = await MacAsync(line, ct).ConfigureAwait(false);
                detail = CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(mac), Encoding.UTF8.GetBytes(line.Mac))
                    ? null
                    : "does not match its mac";
            }

            if (detail is not null)
            {
                return Failed(PreviewRecordFailure.Tampered, $"Line {lineNumber} of preview {previewId.Value} {detail}.");
            }

            entries.Add(new PreviewRecordEntry(line.Seq, line.RecordedAt, line.Body, line.Mac));
            expectedPrev = line.Mac;
            needsNewline = !terminated;
            start = next;
        }

        return entries.Count == 0
            ? Failed(PreviewRecordFailure.Truncated, $"Preview {previewId.Value} holds no entry.")
            : new VerifiedRead(PreviewReadResult.Ok(new PreviewRecord(previewId, entries)), bytes.Length, needsNewline);
    }

    private static string BrokenLink(PreviewRecordLine line, int verifiedCount, string expectedPrev, ReadOnlySpan<byte> segment)
    {
        if (line.Seq != verifiedCount + 1)
        {
            return string.Create(CultureInfo.InvariantCulture, $"has seq {line.Seq} where {verifiedCount + 1} was expected (a gap or a reorder)");
        }

        if (line.Body is null || string.IsNullOrEmpty(line.Mac) || !string.Equals(line.PrevMac, expectedPrev, StringComparison.Ordinal))
        {
            return "does not chain onto the line before it";
        }

        if ((verifiedCount == 0) != (line.Body is PreviewEvent.Created))
        {
            return "is out of place: the record's first event, and only its first, is created";
        }

        return segment.SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(line, AQueenJson.Options))
            ? null
            : "is not in the form the host writes";
    }

    private static VerifiedRead Failed(PreviewRecordFailure failure, string detail)
        => new(PreviewReadResult.Fail(failure, detail), 0, false);

    private Task<string> GenesisAsync(Ulid previewId, CancellationToken ct)
        => _signer.SignAsync(GenesisDomain + "\n" + previewId.Value + "\n", ReadOnlyMemory<byte>.Empty, ct);

    private async Task<PreviewRecordLine> SignAsync(PreviewRecordLine line, CancellationToken ct)
        => line with { Mac = await MacAsync(line, ct).ConfigureAwait(false) };

    private Task<string> MacAsync(PreviewRecordLine line, CancellationToken ct)
        => _signer.SignAsync(
            string.Create(CultureInfo.InvariantCulture, $"{LineDomain}\n{line.PreviewId.Value}\n{line.Seq}\n{line.PrevMac.Length}:{line.PrevMac}\n"),
            JsonSerializer.SerializeToUtf8Bytes(line with { Mac = null }, AQueenJson.Options),
            ct);

    // ERROR_SHARING_VIOLATION (32) or ERROR_LOCK_VIOLATION (33): another writer holds the file.
    private static bool IsSharingViolation(IOException ex) => (ex.HResult & 0xFFFF) is 32 or 33;

    private static bool IsBlank(ReadOnlySpan<byte> segment)
    {
        foreach (var b in segment)
        {
            if (b is not ((byte)' ' or (byte)'\t' or (byte)'\r'))
            {
                return false;
            }
        }

        return true;
    }

    // The 48-bit millisecond time in the id's first ten characters; false past DateTimeOffset's range.
    private static bool TryIdTime(Ulid previewId, out DateTimeOffset time)
    {
        long ms = 0;
        for (var i = 0; i < 10; i++)
        {
            ms = (ms << 5) | (long)Crockford.IndexOf(previewId.Value[i], StringComparison.Ordinal);
        }

        var inRange = ms <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();
        time = inRange ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : default;
        return inRange;
    }

    // A link (junction or symlink) is not a directory this store made, so it is never deleted
    // through. A failed delete is retried by the next expiry pass.
    private bool TryDelete(Ulid previewId, string dir)
    {
        try
        {
            if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint))
            {
                _logger.LogWarning("Preview {PreviewId} is a link, not a preview directory; it is not expired.", previewId.Value);
                return false;
            }

            Directory.Delete(dir, recursive: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Preview {PreviewId} could not be expired; the next expiry pass retries it.", previewId.Value);
            return false;
        }
    }

    private async Task<T> WithGateAsync<T>(Ulid previewId, Func<Task<T>> body, CancellationToken ct)
    {
        PreviewGate gate;
        lock (_gatesLock)
        {
            if (!_gates.TryGetValue(previewId, out gate))
            {
                gate = new PreviewGate();
                _gates[previewId] = gate;
            }

            gate.Users++;
        }

        try
        {
            await gate.Semaphore.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await body().ConfigureAwait(false);
            }
            finally
            {
                gate.Semaphore.Release();
            }
        }
        finally
        {
            lock (_gatesLock)
            {
                if (--gate.Users == 0)
                {
                    _gates.Remove(previewId);
                    gate.Semaphore.Dispose();
                }
            }
        }
    }

    private sealed class PreviewGate
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        public int Users { get; set; }
    }

    // Length: the record's bytes when it verified. NeedsNewline: its last line has no newline.
    private sealed record VerifiedRead(PreviewReadResult Result, long Length, bool NeedsNewline);

    // The on-disk line. Mac is null only while the line is being signed.
    private sealed record PreviewRecordLine(
        Ulid PreviewId,
        long Seq,
        DateTimeOffset RecordedAt,
        PreviewEvent Body,
        string PrevMac,
        string Mac);
}
