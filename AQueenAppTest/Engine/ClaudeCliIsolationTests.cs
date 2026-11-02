using System.Collections;
using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Runtime;
using AQueen.Tests.Mocks;
using AQueen.Types.Configurations;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#833: every claude CLI child (gateway runner and escalation delegate) runs without
    // the owner's MCP servers / user settings and without host secrets. Argument lists,
    // environments and working directories are asserted on the built requests; the only
    // processes started are cmd.exe stand-ins. No claude CLI and no model is invoked.
    [TestClass]
    public class ClaudeCliIsolationTests
    {
        private string _root = null!;
        private string _sandbox = null!;

        [TestInitialize]
        public void Init()
        {
            _root = Path.Combine(Path.GetTempPath(), "aqueen-isolation-test-" + Guid.NewGuid().ToString("N"));
            _sandbox = Path.Combine(_root, "sandbox");
            Directory.CreateDirectory(_sandbox);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        private static Hashtable HostEnvironment() => new()
        {
            ["PATH"] = @"C:\Windows\System32",
            ["ANTHROPIC_BASE_URL"] = "https://anthropic.example",
            ["AQUEEN_LEDGER_HMAC_KEY"] = "ledger-secret",
            ["Comms__ApiKey"] = "comms-secret",
            ["CommsClient__ApiKey"] = "comms-client-secret",
            ["Telegram__BotToken"] = "telegram-secret",
            ["AZURE_DEVOPS_EXT_PAT"] = "pat-secret",
        };

        private static ClaudeCliRunner Runner(string exePath = "claude") =>
            new(Options.Create(new ClaudeCliSettings { ExePath = exePath, Model = string.Empty, TimeoutSeconds = 30 }));

        private static readonly DelegateCallContext Call = new(Ulid.New(), Ulid.New(), Ulid.New(), 1, "escalation");

        private static ClaudeCliDelegate Delegate(IClaudeCliProcess process) =>
            new(
                process,
                new ClaudeCliDelegateSettings
                {
                    ExePath = "claude",
                    Model = string.Empty,
                    MaxTurns = 30,
                    TimeoutSeconds = 600,
                    ProtectedPaths = [],
                },
                new CollectingAuditor());

        private static void AssertIsolationArguments(IReadOnlyList<string> args)
        {
            CollectionAssert.Contains(args.ToList(), "--strict-mcp-config");

            var mcp = args.ToList().IndexOf("--mcp-config");
            Assert.IsTrue(mcp >= 0, "--mcp-config must be passed");
            Assert.AreEqual("""{"mcpServers":{}}""", args[mcp + 1]);

            var sources = args.ToList().IndexOf("--setting-sources");
            Assert.IsTrue(sources >= 0, "--setting-sources must be passed");
            Assert.AreEqual(string.Empty, args[sources + 1], "no user / project / local settings source may load");

            CollectionAssert.Contains(args.ToList(), "--no-session-persistence");
        }

        private static void AssertScrubbedEnvironment(IDictionary<string, string> environment)
        {
            Assert.AreEqual(@"C:\Windows\System32", environment["PATH"]);
            Assert.AreEqual("https://anthropic.example", environment["ANTHROPIC_BASE_URL"]);
            Assert.IsFalse(environment.ContainsKey("AQUEEN_LEDGER_HMAC_KEY"));
            Assert.IsFalse(environment.ContainsKey("Comms__ApiKey"));
            Assert.IsFalse(environment.ContainsKey("CommsClient__ApiKey"));
            Assert.IsFalse(environment.ContainsKey("Telegram__BotToken"));
            Assert.IsFalse(environment.ContainsKey("AZURE_DEVOPS_EXT_PAT"));
        }

        [TestMethod]
        public void Runner_Launch_CarriesIsolationArguments()
        {
            var launch = Runner().BuildLaunch("sys.txt", _sandbox, HostEnvironment());

            AssertIsolationArguments(launch.ArgumentList.ToList());
        }

        // What the child is actually started with: the launcher's environment for the launch.
        [TestMethod]
        public void Runner_Launch_EnvironmentDropsHostSecrets_KeepsPathAndAnthropic()
        {
            var launch = Runner().BuildLaunch(null, _sandbox, HostEnvironment());

            AssertScrubbedEnvironment(ProcessLauncher.BuildEnvironment(launch));
        }

        [TestMethod]
        public void Runner_Launch_EnvironmentIsBuiltFromTheSourceOnly()
        {
            var launch = Runner().BuildLaunch(null, _sandbox, new Hashtable { ["ONLY_VAR"] = "1" });

            var environment = ProcessLauncher.BuildEnvironment(launch);

            var unexpected = environment.Keys.Where(name => name != "ONLY_VAR" && !ProcessLauncher.BuildServerOverrides.ContainsKey(name)).ToList();
            Assert.AreEqual(0, unexpected.Count, "the host process environment must not leak in beside the scrubbed source: " + string.Join(", ", unexpected));
            Assert.AreEqual("1", environment["ONLY_VAR"]);
        }

        // AB#845 security review: the gateway CLI gets agent-influenced prompt content, so a
        // real child (cmd as the stand-in, dumping its environment) must see neither the
        // ledger key, the Comms key nor the managed-identity variables, while the CLI's own
        // ANTHROPIC_* / CLAUDE_* configuration still reaches it.
        [TestMethod]
        public async Task Runner_Child_LacksHostCredentials_AndIdentityVariables_KeepsCliAuth()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("uses cmd.exe as a stand-in for claude to dump its environment; Windows-only.");
                return;
            }

            string[] withheld = ["AQUEEN_LEDGER_HMAC_KEY", "COMMS_API_KEY", "IDENTITY_ENDPOINT", "IDENTITY_HEADER", "MSI_ENDPOINT", "MSI_SECRET"];
            string[] kept = ["ANTHROPIC_BASE_URL", "CLAUDE_CONFIG_DIR"];
            var saved = withheld.Concat(kept).ToDictionary(name => name, Environment.GetEnvironmentVariable);
            try
            {
                foreach (var name in withheld.Concat(kept))
                {
                    Environment.SetEnvironmentVariable(name, $"SENTINEL_AB845_{name}");
                }

                var stdout = await Runner("cmd")
                    .RunAsync(string.Empty, "set\r\nexit 0\r\n", CancellationToken.None)
                    .ConfigureAwait(false);

                foreach (var name in withheld)
                {
                    Assert.IsFalse(stdout.Contains($"SENTINEL_AB845_{name}", StringComparison.Ordinal), $"{name} must not reach the gateway CLI");
                }

                foreach (var name in kept)
                {
                    StringAssert.Contains(stdout, $"{name}=SENTINEL_AB845_{name}", $"{name} is CLI configuration and must reach it");
                }
            }
            finally
            {
                foreach (var (name, value) in saved)
                {
                    Environment.SetEnvironmentVariable(name, value);
                }
            }
        }

        [TestMethod]
        public async Task Runner_RunsInOneStableAQueenDirectory_NotHostCwd()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("uses cmd.exe as a stand-in for claude to print its cwd; Windows-only.");
                return;
            }

            var first = await RunnerCwdAsync().ConfigureAwait(false);
            var second = await RunnerCwdAsync().ConfigureAwait(false);

            var expected = Path.TrimEndingDirectorySeparator(Path.Combine(Path.GetTempPath(), "aqueen-claudecli-cwd"));
            Assert.AreEqual(expected, first, ignoreCase: true, "the runner must run in the stable AQueen-owned directory");
            Assert.AreEqual(first, second, ignoreCase: true, "a per-call directory would add a CLI project entry on every call");
            Assert.IsFalse(
                string.Equals(Path.TrimEndingDirectorySeparator(Directory.GetCurrentDirectory()), first, StringComparison.OrdinalIgnoreCase),
                "the runner must not inherit the host cwd");
            Assert.IsTrue(Directory.Exists(first), "the stable working directory is kept between calls");
        }

        private static async Task<string> RunnerCwdAsync()
        {
            var stdout = await Runner("cmd")
                .RunAsync(string.Empty, "echo CWD=%CD%\r\nexit 0\r\n", CancellationToken.None)
                .ConfigureAwait(false);

            return Path.TrimEndingDirectorySeparator(stdout
                .Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim())
                .First(line => line.StartsWith("CWD=", StringComparison.Ordinal))["CWD=".Length..]);
        }

        [TestMethod]
        public async Task Delegate_Request_CarriesIsolationArguments_AndKeepsSandboxWorkingDir()
        {
            var process = new CapturingProcess();

            await Delegate(process).RunAsync("task", _sandbox, Call, CancellationToken.None).ConfigureAwait(false);

            AssertIsolationArguments(process.LastRequest.Arguments);
            Assert.AreEqual(Path.GetFullPath(_sandbox), process.LastRequest.WorkingDirectory);
        }

        [TestMethod]
        public void Delegate_Request_EnvironmentDropsHostSecrets_KeepsPathAndAnthropic()
        {
            var request = Delegate(new CapturingProcess()).BuildProcessRequest("task", _sandbox, HostEnvironment());

            AssertScrubbedEnvironment(request.Environment.ToDictionary(e => e.Key, e => e.Value, StringComparer.OrdinalIgnoreCase));
        }

        [TestMethod]
        public async Task Process_LaunchesWithTheRequestEnvironment_NotTheHostEnvironment()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("uses 'cmd /c set' to dump the child env; Windows-only.");
                return;
            }

            const string hostOnlyName = "FAKE_AQUEEN_HOST_ONLY_MARKER";
            const string hostOnlyValue = "SENTINEL_HOST_ONLY_0DDBA11";
            const string requestName = "FAKE_AQUEEN_REQUEST_MARKER";
            const string requestValue = "SENTINEL_REQUEST_F00DFACE";
            Environment.SetEnvironmentVariable(hostOnlyName, hostOnlyValue);
            try
            {
                var environment = ClaudeCliIsolation.BuildEnvironment(Environment.GetEnvironmentVariables());
                environment.Remove(hostOnlyName);
                environment[requestName] = requestValue;
                var request = new ClaudeCliProcessRequest(
                    ExePath: "cmd",
                    Arguments: ["/c", "set"],
                    StdinPrompt: string.Empty,
                    WorkingDirectory: _sandbox,
                    TimeoutSeconds: 30,
                    Environment: environment);

                var result = await new ClaudeCliProcess().RunAsync(request, CancellationToken.None).ConfigureAwait(false);

                StringAssert.Contains(result.Stdout, requestValue, "the child must get the request's environment");
                Assert.IsFalse(result.Stdout.Contains(hostOnlyValue, StringComparison.Ordinal),
                    "a host variable absent from the request environment must not reach the child");
            }
            finally
            {
                Environment.SetEnvironmentVariable(hostOnlyName, null);
            }
        }

        [TestMethod]
        [DataRow("AQUEEN_LEDGER_HMAC_KEY")]
        [DataRow("Comms__ApiKey")]
        [DataRow("CommsClient__ApiKey")]
        [DataRow("Telegram__BotToken")]
        [DataRow("COMMS_API_KEY")]
        [DataRow("GITHUB_TOKEN")]
        [DataRow("AZURE_DEVOPS_EXT_PAT")]
        [DataRow("DOTNET_CommsClient__ApiKey")]
        public void IsSecretForClaudeCli_HostSecret_True(string name)
        {
            Assert.IsTrue(ChildEnvironment.IsSecretForClaudeCli(name));
        }

        [TestMethod]
        [DataRow("ANTHROPIC_API_KEY")]
        [DataRow("ANTHROPIC_BASE_URL")]
        [DataRow("CLAUDE_CODE_OAUTH_TOKEN")]
        [DataRow("CLAUDE_CONFIG_DIR")]
        [DataRow("PATH")]
        [DataRow("USERPROFILE")]
        public void IsSecretForClaudeCli_ClaudeConfigurationOrBenign_False(string name)
        {
            Assert.IsFalse(ChildEnvironment.IsSecretForClaudeCli(name));
        }

        private sealed class CapturingProcess : IClaudeCliProcess
        {
            public ClaudeCliProcessRequest LastRequest { get; private set; }

            public Task<ClaudeCliProcessResult> RunAsync(ClaudeCliProcessRequest request, CancellationToken ct)
            {
                LastRequest = request;
                return Task.FromResult(new ClaudeCliProcessResult(
                    0,
                    """{"type":"result","subtype":"success","is_error":false,"num_turns":1,"result":"done","total_cost_usd":0}""",
                    string.Empty));
            }
        }
    }
}
