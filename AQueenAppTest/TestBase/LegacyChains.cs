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
        public static async Task<string> WriteLedgerAsync(string runDirectory, ILedgerChainSigner signer, Ulid runId, int steps = 2)
        {
            ArgumentNullException.ThrowIfNull(signer);
            Directory.CreateDirectory(runDirectory);
            var prevHash = signer.LegacyGenesisSeed;
            var lines = new List<string>();
            for (var step = 1; step <= steps; step++)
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
