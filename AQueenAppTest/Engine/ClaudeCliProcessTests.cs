using System.Collections.Specialized;
using AQueen.App.Engine.ModelGateway;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#571: the escalation delegate runs claude with --dangerously-skip-permissions,
    // so the child process must not inherit the host's credentials. ScrubSensitiveEnv
    // strips credential-shaped env var names before launch.
    [TestClass]
    public class ClaudeCliProcessTests
    {
        [TestMethod]
        public void ScrubSensitiveEnv_RemovesCredentialVars_KeepsBenign()
        {
            var env = new StringDictionary
            {
                ["PATH"] = "C:\\bin",
                ["USERPROFILE"] = "C:\\Users\\x",
                ["SYSTEMROOT"] = "C:\\Windows",
                ["LD_LIBRARY_PATH"] = "/usr/lib",
                ["MY_TOOL_PATH"] = "C:\\tool",
                ["AZURE_DEVOPS_EXT_PAT"] = "pat-secret",
                ["COMMS_API_KEY"] = "comms-secret",
                ["ANTHROPIC_API_KEY"] = "ak-secret",
                ["GITHUB_TOKEN"] = "tok",
                ["DB_PASSWORD"] = "pw",
                ["MY_SECRET"] = "s",
                ["SOME_CREDENTIAL"] = "c",
            };

            ClaudeCliProcess.ScrubSensitiveEnv(env);

            Assert.IsTrue(env.ContainsKey("PATH"), "benign PATH must remain");
            Assert.IsTrue(env.ContainsKey("USERPROFILE"), "benign USERPROFILE must remain");
            Assert.IsTrue(env.ContainsKey("SYSTEMROOT"), "benign SYSTEMROOT must remain");
            Assert.IsTrue(env.ContainsKey("LD_LIBRARY_PATH"), "*_PATH must NOT be stripped by the _PAT rule");
            Assert.IsTrue(env.ContainsKey("MY_TOOL_PATH"), "*_PATH must NOT be stripped by the _PAT rule");
            Assert.IsFalse(env.ContainsKey("AZURE_DEVOPS_EXT_PAT"), "ADO PAT must be stripped");
            Assert.IsFalse(env.ContainsKey("COMMS_API_KEY"));
            Assert.IsFalse(env.ContainsKey("ANTHROPIC_API_KEY"));
            Assert.IsFalse(env.ContainsKey("GITHUB_TOKEN"));
            Assert.IsFalse(env.ContainsKey("DB_PASSWORD"));
            Assert.IsFalse(env.ContainsKey("MY_SECRET"));
            Assert.IsFalse(env.ContainsKey("SOME_CREDENTIAL"));
        }

        // AB#818: host credentials the AB#571 markers missed are stripped too.
        [TestMethod]
        [DataRow("AQUEEN_LEDGER_HMAC_KEY")]
        [DataRow("aqueen_ledger_hmac_key")]
        [DataRow("LEDGER_HMAC_KEY")]
        [DataRow("Ledger__HmacKey")]
        [DataRow("MY_BOTTOKEN")]
        [DataRow("CommsClient__BaseAddress")]
        [DataRow("CommsClient:BaseAddress")]
        [DataRow("Comms__ChannelId")]
        [DataRow("Comms:ChannelId")]
        [DataRow("Telegram__ChatId")]
        [DataRow("Telegram:ChatId")]
        [DataRow("DOTNET_Comms__ChannelId")]
        [DataRow("ASPNETCORE_Telegram__ChatId")]
        [DataRow("DOTNET_AQUEEN_LEDGER_HMAC_KEY")]
        public void ScrubSensitiveEnv_HostCredential_Removed(string name)
        {
            // Retrieve
            var env = new StringDictionary { [name] = "secret", ["PATH"] = "C:\\bin" };

            // Capture
            ClaudeCliProcess.ScrubSensitiveEnv(env);

            // Assert
            Assert.IsFalse(env.ContainsKey(name), $"{name} must be stripped");
            Assert.IsTrue(env.ContainsKey("PATH"));
        }

        // The CLI reads its own ANTHROPIC_* configuration, and the delegate has no
        // NuGet exemption: AB#818 added neither rule here.
        [TestMethod]
        public void ScrubSensitiveEnv_AnthropicConfigKept_NuGetTokenStillStripped()
        {
            // Retrieve
            var env = new StringDictionary
            {
                ["ANTHROPIC_BASE_URL"] = "https://example.invalid",
                ["ANTHROPIC_MODEL"] = "m",
                ["NUGET_AUTH_TOKEN"] = "feed-token",
                ["NuGetPackageSourceCredentials_myfeed"] = "Username=u;Password=p",
            };

            // Capture
            ClaudeCliProcess.ScrubSensitiveEnv(env);

            // Assert
            Assert.IsTrue(env.ContainsKey("ANTHROPIC_BASE_URL"));
            Assert.IsTrue(env.ContainsKey("ANTHROPIC_MODEL"));
            Assert.IsFalse(env.ContainsKey("NUGET_AUTH_TOKEN"));
            Assert.IsFalse(env.ContainsKey("NuGetPackageSourceCredentials_myfeed"), "the repo-code NuGet exemption must not reach the delegate");
        }

        [TestMethod]
        public void ScrubSensitiveEnv_NullSafe()
        {
            ClaudeCliProcess.ScrubSensitiveEnv(null!);
        }

        [TestMethod]
        public async Task ScrubbedEnv_ReachesChildProcess_SecretAbsent_BenignPresent()
        {
            // AB#573: prove the scrub reaches a REAL child process, not just a dictionary.
            // Launch a real process via ClaudeCliProcess (cmd /c set dumps the child env;
            // no claude, no throttle) with credential-named sentinels + a benign sentinel
            // put straight into the request environment (AB#833: so ScrubSensitiveEnv, not
            // the request builder, is what removes them; the delegate request keeps
            // ANTHROPIC_* / CLAUDE_*); each secret's VALUE must be ABSENT from the child env dump
            // (scrubbed) while the benign value is present (env passed, not wholesale
            // cleared). Windows-only: CI runs on windows-latest.
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("uses 'cmd /c set' to dump the child env; Windows-only.");
                return;
            }

            const string benignValue = "SENTINEL_BENIGN_CAFEBABE";
            string[] secretValues = ["SENTINEL_SECRET_DEADBEEF", "SENTINEL_OAUTH_8BADF00D", "SENTINEL_APIKEY_FEEDC0DE"];

            var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
            {
                environment[(string)entry.Key] = (string)entry.Value;
            }
            environment["FAKE_AQUEEN_MARKER"] = benignValue;
            environment["FAKE_AQUEEN_TOKEN"] = secretValues[0];
            environment["CLAUDE_CODE_OAUTH_TOKEN"] = secretValues[1];
            environment["ANTHROPIC_API_KEY"] = secretValues[2];
            var dir = Path.Combine(Path.GetTempPath(), $"aqueen-scrub-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            try
            {
                var request = new ClaudeCliProcessRequest(
                    ExePath: "cmd",
                    Arguments: ["/c", "set"],
                    StdinPrompt: string.Empty,
                    WorkingDirectory: dir,
                    TimeoutSeconds: 30,
                    Environment: environment);

                var result = await new ClaudeCliProcess().RunAsync(request, CancellationToken.None).ConfigureAwait(false);

                StringAssert.Contains(result.Stdout, benignValue,
                    "the child must inherit non-credential env (proves env was passed, not cleared)");
                foreach (var secretValue in secretValues)
                {
                    Assert.IsFalse(result.Stdout.Contains(secretValue, StringComparison.Ordinal),
                        $"a credential-named env var's VALUE ({secretValue}) must be scrubbed from the child process");
                }
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
            }
        }
    }
}
