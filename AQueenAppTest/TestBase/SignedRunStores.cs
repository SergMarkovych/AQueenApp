using AQueen.App.Engine.Persistence;
using AQueen.Tests.Mocks;

namespace AQueen.Tests.TestBase
{
    // AB#832: a RunStore wired like production — ledger chained, outcome.json signed and
    // (AB#849) journal.jsonl chained, all keyed by the one ledger key.
    internal static class SignedRunStores
    {
        public const string TestKey = "outcome-signature-test-key";

        public static ILedgerChainSigner LedgerSigner(string key = TestKey)
            => new HmacLedgerChainSigner(new FixedSecretProvider(HmacLedgerChainSigner.KeyName, key));

        public static RunStore Create(string runsRoot, string key = TestKey)
        {
            var ledgerSigner = LedgerSigner(key);
            return new RunStore(runsRoot, ledgerSigner, new HmacOutcomeSigner(ledgerSigner), new HmacJournalSigner(ledgerSigner));
        }
    }
}
