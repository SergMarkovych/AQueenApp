using System.Text.Json;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Runtime;
using AQueen.Types.Enums;
using AQueen.Types.Ledger;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // Drives run_tests against a copy of the real SampleProject fixture — a real
    // subprocess test, not a mock.
    [TestClass]
    public class RunTestsHandlerTests
    {
        private string _sampleRoot;
        private string _workingDir;

        [TestInitialize]
        public void Setup()
        {
            _sampleRoot = Path.Combine(Path.GetTempPath(), $"aqueen-sample-{Guid.NewGuid():N}");
            _workingDir = SampleProjectCopy.Create(_sampleRoot);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_sampleRoot, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        [TestMethod]
        public async Task RunTests_AgainstFixture_BeforePatch_ExitsNonZero()
        {
            var contract = ContractFactory.IdeContract(_workingDir);
            var dispatcher = new ActionDispatcher([new RunTestsHandler()]);

            var action = new AgentAction(ActionKind.RunTests, JsonDocument.Parse("{}").RootElement);
            var result = await dispatcher.DispatchAsync(action, contract, CancellationToken.None).ConfigureAwait(false);

            // The handler ran; the test FAILURE is in exitCode.
            Assert.AreEqual(ActionResultStatus.Ok, result.Status);
            Assert.AreNotEqual(0, result.Output.GetProperty("exitCode").GetInt32());
            Assert.AreEqual("dotnet test", result.Output.GetProperty("command").GetString());
        }

        [TestMethod]
        public async Task RunTests_DoesNotInheritAnthropicApiKey()
        {
            const string sentinel = "AQUEEN-TEST-SENTINEL-DO-NOT-LEAK";
            Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", sentinel);
            try
            {
                var contract = ContractFactory.IdeContract(_workingDir);
                var dispatcher = new ActionDispatcher([new RunTestsHandler()]);

                var action = new AgentAction(ActionKind.RunTests, JsonDocument.Parse("{}").RootElement);
                var result = await dispatcher.DispatchAsync(action, contract, CancellationToken.None).ConfigureAwait(false);

                var stdout = result.Output.GetProperty("stdout").GetString() ?? string.Empty;
                var stderr = result.Output.GetProperty("stderr").GetString() ?? string.Empty;
                Assert.IsFalse(stdout.Contains(sentinel, StringComparison.Ordinal), "API key leaked to child stdout.");
                Assert.IsFalse(stderr.Contains(sentinel, StringComparison.Ordinal), "API key leaked to child stderr.");
            }
            finally
            {
                Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", null);
            }
        }
    }
}
