using System.Text.Json;
using AQueen.Types.Serialization;

namespace AQueen.App.Business.Run
{
    // Read side of the on-disk run artifacts the run API serves (runs/<runId>/).
    // Every open shares ReadWrite | Delete: the engine appends to the .jsonl files and
    // rewrites the .json ones while a run is live, and the File.ReadAll* helpers open
    // with FileShare.Read — which fails the writer's open-for-write for as long as an
    // API read holds the file. A dashboard poll must never fail an engine write.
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
        // still empty (a writer's FileMode.Create truncates before it writes).
        public static async Task<T> ReadJsonAsync<T>(string path, CancellationToken ct)
            where T : class
        {
            var stream = OpenShared(path);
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
            var stream = OpenShared(path);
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

        private static FileStream OpenShared(string path)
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
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // Not written yet (run still Pending, or it stopped before producing it).
                return null;
            }
        }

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
