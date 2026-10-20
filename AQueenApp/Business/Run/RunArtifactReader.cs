using System.Diagnostics;
using System.Text.Json;
using AQueen.Types.Serialization;

namespace AQueen.App.Business.Run
{
    // Read side of the on-disk run artifacts the run API serves (runs/<runId>/).
    // Every open shares ReadWrite | Delete: while a run is live the engine appends to the
    // .jsonl files and swaps the .json ones in whole (RunStore.WriteAtomicAsync — its
    // File.Replace needs FileShare.Delete), and the File.ReadAll* helpers open with
    // FileShare.Read — which fails the engine's write for as long as an API read holds
    // the file. A dashboard poll must never fail an engine write.
    internal static class RunArtifactReader
    {
        // One record per non-blank line; empty when the file does not exist yet.
        public static async Task<IReadOnlyList<T>> ReadJsonLinesAsync<T>(string path, CancellationToken ct)
        {
            var lines = await ReadLinesAsync(path, ct).ConfigureAwait(false);
            var records = new List<T>(lines.Count);
            for (var i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                T record;
                try
                {
                    record = JsonSerializer.Deserialize<T>(line, AQueenJson.Options);
                }
                catch (JsonException) when (IsLastContentLine(lines, i))
                {
                    // Partial-line tolerance per docs/03-execution-truth.md §5.1:
                    // a crash mid-write (or a read racing a live append) leaves a
                    // partial last line — skip it. A parse failure on any EARLIER
                    // line is genuine mid-file corruption of the artifact and must
                    // fail loud, never be served as a 200 with a silent hole.
                    break;
                }

                if (record is not null)
                {
                    records.Add(record);
                }
            }

            return records;
        }

        // The deserialized document, or null when the file does not exist yet or is
        // zero-length. A non-empty document that fails to parse throws: RunStore swaps
        // these files in whole, so a parse failure is corruption, not a torn read.
        public static async Task<T> ReadJsonAsync<T>(string path, CancellationToken ct)
            where T : class
        {
            var stream = await OpenSharedAsync(path, ct).ConfigureAwait(false);
            if (stream is null)
            {
                return null;
            }

            await using (stream.ConfigureAwait(false))
            {
                if (stream.Length == 0)
                {
                    return null;
                }

                return await JsonSerializer.DeserializeAsync<T>(stream, AQueenJson.Options, ct).ConfigureAwait(false);
            }
        }

        private static async Task<List<string>> ReadLinesAsync(string path, CancellationToken ct)
        {
            var lines = new List<string>();
            var stream = await OpenSharedAsync(path, ct).ConfigureAwait(false);
            if (stream is null)
            {
                return lines;
            }

            using var reader = new StreamReader(stream);
            string line;
            while ((line = await reader.ReadLineAsync(ct).ConfigureAwait(false)) is not null)
            {
                lines.Add(line);
            }

            return lines;
        }

        // On Windows, a reader opening during RunStore's File.Replace swap sees one of two
        // brief windows instead of either document: a sharing violation (the swap holds
        // the destination unshared) or no file at all (the old one is moved away before
        // the new one lands). Both are retried against a time bound, not an attempt count,
        // since back-to-back swaps on a slow host can outlast any fixed number of tries.
        // A missing file is retried until MissingRetryBudget has elapsed — long enough to
        // cover a swap on a slow host, short enough that a file genuinely not written yet
        // still answers quickly — then means "not written yet" (null). A sharing violation
        // is retried until SharingRetryBudget has elapsed, and one that outlasts it fails
        // loud: a file held that long is a real problem, not a swap.
        internal static async Task<FileStream> OpenSharedAsync(string path, CancellationToken ct)
        {
            var started = Stopwatch.GetTimestamp();
            while (true)
            {
                try
                {
                    return new FileStream(
                        path,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete,
                        bufferSize: 4096,
                        FileOptions.Asynchronous | FileOptions.SequentialScan);
                }
                catch (DirectoryNotFoundException)
                {
                    // No run tree yet (run still Pending).
                    return null;
                }
                catch (FileNotFoundException) when (Stopwatch.GetElapsedTime(started) < MissingRetryBudget)
                {
                    // Possibly mid-swap: look again after the delay below.
                }
                catch (FileNotFoundException)
                {
                    // Not written yet (or the run stopped before producing it).
                    return null;
                }
                catch (IOException ex) when (IsSharingViolation(ex) && Stopwatch.GetElapsedTime(started) < SharingRetryBudget)
                {
                    // Mid-swap: look again after the delay below.
                }

                await Task.Delay(SwapRetryDelay, ct).ConfigureAwait(false);
            }
        }

        private static readonly TimeSpan MissingRetryBudget = TimeSpan.FromMilliseconds(250);

        private static readonly TimeSpan SharingRetryBudget = TimeSpan.FromSeconds(1);

        private static readonly TimeSpan SwapRetryDelay = TimeSpan.FromMilliseconds(10);

        // ERROR_SHARING_VIOLATION (32) / ERROR_LOCK_VIOLATION (33) as HRESULTs.
        private static bool IsSharingViolation(IOException ex)
            => ex.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021);

        // A torn write only ever affects the FINAL record. A line is the last
        // content line when every later line is blank, so a parse failure there is
        // a truncated tail (skip-safe), not mid-file corruption (must fail loud).
        private static bool IsLastContentLine(List<string> lines, int index)
        {
            for (var j = index + 1; j < lines.Count; j++)
            {
                if (!string.IsNullOrWhiteSpace(lines[j]))
                {
                    return false;
                }
            }
            return true;
        }
    }
}
