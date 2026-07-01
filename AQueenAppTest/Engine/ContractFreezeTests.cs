using AQueen.App.Engine.Persistence;
using AQueen.Tests.Engine;
using AQueen.Types.Acceptance;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.EnginePersistence
{
    // AB#753: contract freeze by content-hash. The persisted contract.json is
    // authoritative — the Critic must never judge a rewritten frozen contract as if it
    // were the one sealed before execution (criteria-fixed-before-execution guarantee).
    [TestClass]
    public class ContractFreezeTests
    {
        private string _runsRoot;
        private RunStore _store;

        [TestInitialize]
        public void Setup()
        {
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-freeze-{Guid.NewGuid():N}");
            _store = new RunStore(_runsRoot);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task UntamperedFrozenContract_VerifiesCleanly()
        {
            var contract = CriticTestBuilders.ContractWithCriteria();
            await _store.WriteContractAsync(contract, CancellationToken.None).ConfigureAwait(false);

            // The ref the acceptance decision will carry is the canonical content-address
            // of the sealed contract; the freshly-written contract.json must match it.
            await _store.VerifyContractFreezeAsync(
                contract.RunId, AcceptanceRefs.ContractRef(contract), CancellationToken.None)
                .ConfigureAwait(false);
        }

        [TestMethod]
        public async Task TamperedFrozenContract_IsDetected()
        {
            var contract = CriticTestBuilders.ContractWithCriteria();
            await _store.WriteContractAsync(contract, CancellationToken.None).ConfigureAwait(false);
            var expectedRef = AcceptanceRefs.ContractRef(contract);

            // Rewrite the frozen contract's goal on disk — a different sealed criterion set.
            var path = Path.Combine(_store.RunDirectory(contract.RunId), "contract.json");
            var json = await File.ReadAllTextAsync(path).ConfigureAwait(false);
            var tampered = json.Replace("make the failing test pass", "do something else entirely",
                StringComparison.Ordinal);
            Assert.AreNotEqual(json, tampered, "Precondition: the tamper must actually change the file.");
            await File.WriteAllTextAsync(path, tampered).ConfigureAwait(false);

            await Assert.ThrowsExactlyAsync<ContractFreezeException>(
                () => _store.VerifyContractFreezeAsync(contract.RunId, expectedRef, CancellationToken.None))
                .ConfigureAwait(false);
        }

        [TestMethod]
        public async Task MissingFrozenContract_FailsClosed()
        {
            var contract = CriticTestBuilders.ContractWithCriteria();
            // No WriteContractAsync — contract.json does not exist.

            await Assert.ThrowsExactlyAsync<ContractFreezeException>(
                () => _store.VerifyContractFreezeAsync(
                    contract.RunId, AcceptanceRefs.ContractRef(contract), CancellationToken.None))
                .ConfigureAwait(false);
        }
    }
}
