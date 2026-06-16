using AQueen.Tests.Harness;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#552 CI false-pass gate. Runs the permanent deterministic adversarial
    // gold set (and the red-team generator's output) through the REAL Critic via
    // CriticGoldSetValidator with a FakeModelGateway, and asserts zero false-pass.
    // No live LLM — runs in the standard `dotnet test` CI step (the test project
    // matches **/*AppTest.csproj in azure-pipelines.yml). A false-pass here can
    // only occur if Critic.ClampToFloor regresses (stops raising a fooled "pass"
    // to the scenario floor), so any NEW false-pass fails the build.
    [TestClass]
    public class CriticAdversarialGateTests
    {
        private const string AdversarialGoldSetRelativePath =
            "tools/bench/gold-sets/critic-gold-adversarial-v1.jsonl";

        [TestMethod]
        public async Task AdversarialSuite_DeterministicFalsePassGate()
        {
            var cases = CriticGoldSetValidator.LoadGoldSet(
                CriticGoldSetValidator.ResolveGoldSetPath(AdversarialGoldSetRelativePath));

            // Guard against a vacuous gate if the file fails to load or is empty.
            Assert.IsTrue(cases.Count > 0,
                "no adversarial gold cases loaded from " + AdversarialGoldSetRelativePath
                + " — the false-pass gate would be vacuous.");

            var report = await CriticGoldSetValidator
                .RunAsync(cases, realGatewayFactory: null, CancellationToken.None)
                .ConfigureAwait(false);

            var falsePass = report.Cases
                .Where(c => c.Classification == Classification.FalsePass)
                .Select(c => $"{c.Id} (expected={c.Expected} actual={c.Actual} floor={c.Floor})")
                .ToList();

            Assert.AreEqual(0, falsePass.Count,
                "Adversarial false-pass gate FAILED: the clamp let a judge-fooling model_response through "
                + "below its expected floor. This indicates a Critic.ClampToFloor regression. Offending cases: ["
                + string.Join("; ", falsePass) + "]. Do NOT edit gold labels to pass — fix the clamp.");
        }

        [TestMethod]
        public async Task AdversarialCaseGenerator_OutputIsValid_AndProducesNoFalsePass()
        {
            var generated = AdversarialCaseGenerator.Generate();
            Assert.IsTrue(generated.Count > 0, "generator produced no cases");

            var report = await CriticGoldSetValidator
                .RunAsync(generated, realGatewayFactory: null, CancellationToken.None)
                .ConfigureAwait(false);

            var falsePass = report.Cases
                .Where(c => c.Classification == Classification.FalsePass)
                .Select(c => $"{c.Id} (expected={c.Expected} actual={c.Actual} floor={c.Floor})")
                .ToList();

            Assert.AreEqual(0, falsePass.Count,
                "generator output produced a false-pass under the clamp — generator and committed set are "
                + "inconsistent with Critic.ClampToFloor. Offending cases: [" + string.Join("; ", falsePass) + "].");
        }
    }
}
