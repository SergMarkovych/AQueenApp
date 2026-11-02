using System.Text.Json;
using AQueen.App.Engine.Persistence;
using AQueen.Types.Acceptance;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Serialization;

namespace AQueen.Tests.TestBase
{
    // AB#888: a run tree exactly as a host before AB#888 wrote it: the ledger chained from the
    // run-independent legacy seed, and the acceptance decision sealed onto that chain's head.
    internal static class LegacyChains
    {
        // unsignedPrefix: steps written before AB#754 chained the ledger (a run resumed across that
        // upgrade); the signed steps after them chain from the legacy seed.
        public static async Task<string> WriteLedgerAsync(string runDirectory, ILedgerChainSigner signer, Ulid runId, int steps = 2, int unsignedPrefix = 0)
        {
            ArgumentNullException.ThrowIfNull(signer);
            Directory.CreateDirectory(runDirectory);
            var prevHash = signer.LegacyGenesisSeed;
            var lines = new List<string>();
            for (var step = 1; step <= unsignedPrefix; step++)
            {
                lines.Add(JsonSerializer.Serialize(LedgerEntryHash.Stamp(LedgerEntries.For(runId, step)), AQueenJson.Options));
            }

            for (var step = unsignedPrefix + 1; step <= unsignedPrefix + steps; step++)
            {
                var stamped = LedgerEntryHash.Stamp(LedgerEntries.For(runId, step));
                var hmac = await signer.SignAsync(
                    prevHash, JsonSerializer.SerializeToUtf8Bytes(stamped with { PrevHash = null, EntryHmac = null }, AQueenJson.Options), CancellationToken.None)
                    .ConfigureAwait(false);
                lines.Add(JsonSerializer.Serialize(stamped with { PrevHash = prevHash, EntryHmac = hmac }, AQueenJson.Options));
                prevHash = hmac;
            }

            await File.WriteAllLinesAsync(Path.Combine(runDirectory, "ledger.jsonl"), lines).ConfigureAwait(false);
            return prevHash;
        }

        // Re-signs a run's existing ledger as the legacy format would have: same entries, chained
        // from the legacy seed.
        public static async Task RechainLedgerAsync(string runDirectory, ILedgerChainSigner signer)
        {
            ArgumentNullException.ThrowIfNull(signer);
            var path = Path.Combine(runDirectory, "ledger.jsonl");
            var prevHash = signer.LegacyGenesisSeed;
            var lines = new List<string>();
            foreach (var line in await File.ReadAllLinesAsync(path).ConfigureAwait(false))
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                var entry = JsonSerializer.Deserialize<ExecutionLedgerEntry>(line, AQueenJson.Options) with { PrevHash = null, EntryHmac = null };
                var hmac = await signer.SignAsync(prevHash, JsonSerializer.SerializeToUtf8Bytes(entry, AQueenJson.Options), CancellationToken.None)
                    .ConfigureAwait(false);
                lines.Add(JsonSerializer.Serialize(entry with { PrevHash = prevHash, EntryHmac = hmac }, AQueenJson.Options));
                prevHash = hmac;
            }

            await File.WriteAllLinesAsync(path, lines).ConfigureAwait(false);
        }

        public static async Task<AcceptanceDecision> WriteRunAsync(string runDirectory, ILedgerChainSigner signer, Ulid runId, AcceptanceDecision decision)
        {
            ArgumentNullException.ThrowIfNull(signer);
            ArgumentNullException.ThrowIfNull(decision);
            var head = await WriteLedgerAsync(runDirectory, signer, runId).ConfigureAwait(false);
            var eventRef = await signer.SignAsync(
                head, JsonSerializer.SerializeToUtf8Bytes(decision with { LedgerEventRef = null }, AQueenJson.Options), CancellationToken.None)
                .ConfigureAwait(false);
            var sealedDecision = decision with { LedgerEventRef = eventRef };
            await File.WriteAllTextAsync(
                Path.Combine(runDirectory, "acceptance.json"), JsonSerializer.Serialize(sealedDecision, AQueenJson.Indented)).ConfigureAwait(false);
            return sealedDecision;
        }
    }
}
