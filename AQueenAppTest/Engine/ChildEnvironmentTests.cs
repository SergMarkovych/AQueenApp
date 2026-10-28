using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Repair;
using AQueen.App.Engine.Runtime;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#818: a child that runs repo code (run_tests, criteria verification, reference
    // tests) must not inherit host secrets, while restore / SDK variables survive.
    // Only launch environments are built here; no process is started.
    [TestClass]
    public class ChildEnvironmentTests
    {
        [TestMethod]
        [DataRow("ANTHROPIC_API_KEY")]
        [DataRow("anthropic_base_url")]
        [DataRow("AQUEEN_LEDGER_HMAC_KEY")]
        [DataRow("aqueen_ledger_hmac_key")]
        [DataRow("CommsClient__ApiKey")]
        [DataRow("CommsClient__BaseAddress")]
        [DataRow("commsclient:apikey")]
        [DataRow("Comms__ChannelId")]
        [DataRow("Telegram__ChatId")]
        [DataRow("COMMS_API_KEY")]
        [DataRow("TELEGRAM_BOT_TOKEN")]
        [DataRow("GITHUB_TOKEN")]
        [DataRow("SYSTEM_ACCESSTOKEN")]
        [DataRow("AZURE_CLIENT_SECRET")]
        [DataRow("DB_PASSWORD")]
        [DataRow("Foo__HmacKey")]
        [DataRow("DOTNET_CommsClient__ApiKey")]
        [DataRow("ASPNETCORE_Comms__ChannelId")]
        [DataRow("DOTNET_AQUEEN_LEDGER_HMAC_KEY")]
        [DataRow("AZURE_DEVOPS_EXT_PAT")]
        [DataRow("AZURE_DEVOPS_EXT_GITHUB_PAT")]
        [DataRow("GH_PAT")]
        [DataRow("gh_pat")]
        [DataRow("MY_PASSWD")]
        [DataRow("AZURE_CREDENTIAL_FILE")]
        [DataRow("IDENTITY_ENDPOINT")]
        [DataRow("IDENTITY_HEADER")]
        [DataRow("identity_header")]
        [DataRow("IDENTITY_SERVER_THUMBPRINT")]
        [DataRow("IMDS_ENDPOINT")]
        [DataRow("MSI_ENDPOINT")]
        [DataRow("MSI_SECRET")]
        [DataRow("AZURE_FEDERATED_TOKEN_FILE")]
        [DataRow("AZURE_CLIENT_CERTIFICATE_PATH")]
        [DataRow("AZURE_CLIENT_CERTIFICATE_PASSWORD")]
        [DataRow("DOTNET_IDENTITY_HEADER")]
        public void Scrub_SecretName_Removed(string name)
        {
            // Retrieve
            var environment = Environment(name, "PATH");

            // Capture
            var removed = Withhold(environment);

            // Assert
            CollectionAssert.AreEqual(new[] { name }, removed.ToArray());
            Assert.IsFalse(environment.ContainsKey(name));
            Assert.IsTrue(environment.ContainsKey("PATH"));
        }

        [TestMethod]
        [DataRow("PATH")]
        [DataRow("TEMP")]
        [DataRow("USERPROFILE")]
        [DataRow("DOTNET_ROOT")]
        [DataRow("DOTNET_CLI_HOME")]
        [DataRow("DOTNET_NOLOGO")]
        [DataRow("NUGET_PACKAGES")]
        [DataRow("NUGET_AUTH_TOKEN")]
        [DataRow("nuget_http_cache_path")]
        [DataRow("VSS_NUGET_ACCESSTOKEN")]
        [DataRow("VSS_NUGET_EXTERNAL_FEED_ENDPOINTS")]
        [DataRow("ASPNETCORE_ENVIRONMENT")]
        [DataRow("NuGetPackageSourceCredentials_myfeed")]
        [DataRow("NUGETPACKAGESOURCECREDENTIALS_MYFEED")]
        public void Scrub_ToolchainName_Kept(string name)
        {
            // Retrieve
            var environment = Environment(name);

            // Capture
            var removed = Withhold(environment);

            // Assert
            Assert.AreEqual(0, removed.Count);
            Assert.IsTrue(environment.ContainsKey(name));
        }

        // AB#850: with these a child could mint the app's managed-identity token. The
        // Claude CLI delegate keeps its own scrub, which takes the host-credential subset.
        [TestMethod]
        [DataRow("IDENTITY_ENDPOINT")]
        [DataRow("IDENTITY_HEADER")]
        [DataRow("IDENTITY_SERVER_THUMBPRINT")]
        [DataRow("IMDS_ENDPOINT")]
        [DataRow("MSI_ENDPOINT")]
        [DataRow("MSI_SECRET")]
        [DataRow("AZURE_FEDERATED_TOKEN_FILE")]
        [DataRow("AZURE_CLIENT_CERTIFICATE_PATH")]
        [DataRow("AZURE_CLIENT_CERTIFICATE_PASSWORD")]
        public void ManagedIdentityName_IsHostCredential_AndClaudeCliScrubsIt(string name)
        {
            // Retrieve
            var environment = new System.Collections.Specialized.StringDictionary { [name] = "x", ["PATH"] = "p" };

            // Capture
            var isHostCredential = ChildEnvironment.IsHostCredential(name);
            ClaudeCliProcess.ScrubSensitiveEnv(environment);

            // Assert
            Assert.IsTrue(isHostCredential);
            Assert.IsFalse(environment.ContainsKey(name));
            Assert.IsTrue(environment.ContainsKey("PATH"));
        }

        [TestMethod]
        public void ProcessLauncher_BuildEnvironment_ScrubsInheritedSecrets()
        {
            // Retrieve
            var names = InheritedNames();
            SetInherited(names);
            try
            {
                // Capture
                var environment = ProcessLauncher.BuildEnvironment(ProcessLaunch.ForCommand("dotnet test", Path.GetTempPath(), TimeSpan.FromMinutes(1)));

                // Assert
                AssertScrubbed(environment, names);
            }
            finally
            {
                ClearInherited(names);
            }
        }

        [TestMethod]
        public void ReferenceTestsRunner_CreateLaunch_ScrubsInheritedSecrets()
        {
            // Retrieve
            var names = InheritedNames();
            SetInherited(names);
            try
            {
                // Capture
                var launch = ReferenceTestsRunner.CreateLaunch(
                    Path.GetTempPath(),
                    new ReferenceTestsInvocation(Path.GetTempPath(), "dotnet", ["test"]),
                    TimeSpan.FromMinutes(1));

                // Assert
                AssertScrubbed(ProcessLauncher.BuildEnvironment(launch), names);
                CollectionAssert.AreEqual(new[] { "test" }, launch.ArgumentList.ToArray());
            }
            finally
            {
                ClearInherited(names);
            }
        }

        private static Dictionary<string, string> Environment(params string[] names)
            => names.ToDictionary(name => name, _ => "x", StringComparer.OrdinalIgnoreCase);

        // The launcher's default withholding: removes from the environment, in place, the
        // names ProcessLauncher.BuildEnvironment does not pass on; returns them.
        internal static List<string> Withhold(Dictionary<string, string> environment)
        {
            var built = ProcessLauncher.BuildEnvironment(
                new ProcessLaunch { FileName = "dotnet", Timeout = TimeSpan.FromMinutes(1), Environment = environment });
            var removed = environment.Keys.Where(name => !built.ContainsKey(name)).ToList();
            foreach (var name in removed)
            {
                environment.Remove(name);
            }

            return removed;
        }

        // Unique names, so setting them on this process cannot disturb another test.
        private static (string ApiKey, string Comms, string Token, string NuGet, string DotNet) InheritedNames()
        {
            var id = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
            return ($"AQT_{id}_ApiKey", $"Comms__AQT{id}", $"AQT_{id}_TOKEN", $"NUGET_AQT_{id}_TOKEN", $"DOTNET_AQT_{id}");
        }

        private static void SetInherited((string ApiKey, string Comms, string Token, string NuGet, string DotNet) names)
        {
            System.Environment.SetEnvironmentVariable(names.ApiKey, "fake-secret");
            System.Environment.SetEnvironmentVariable(names.Comms, "fake-secret");
            System.Environment.SetEnvironmentVariable(names.Token, "fake-secret");
            System.Environment.SetEnvironmentVariable(names.NuGet, "fake-feed-token");
            System.Environment.SetEnvironmentVariable(names.DotNet, "1");
        }

        private static void ClearInherited((string ApiKey, string Comms, string Token, string NuGet, string DotNet) names)
        {
            System.Environment.SetEnvironmentVariable(names.ApiKey, null);
            System.Environment.SetEnvironmentVariable(names.Comms, null);
            System.Environment.SetEnvironmentVariable(names.Token, null);
            System.Environment.SetEnvironmentVariable(names.NuGet, null);
            System.Environment.SetEnvironmentVariable(names.DotNet, null);
        }

        private static void AssertScrubbed(
            IDictionary<string, string> environment,
            (string ApiKey, string Comms, string Token, string NuGet, string DotNet) names)
        {
            Assert.IsFalse(environment.ContainsKey(names.ApiKey));
            Assert.IsFalse(environment.ContainsKey(names.Comms));
            Assert.IsFalse(environment.ContainsKey(names.Token));
            Assert.IsTrue(environment.ContainsKey(names.NuGet), "NUGET_* must survive for restore");
            Assert.IsTrue(environment.ContainsKey(names.DotNet), "DOTNET_* must survive");
            Assert.IsTrue(environment.Keys.Any(key => string.Equals(key, "PATH", StringComparison.OrdinalIgnoreCase)), "PATH must survive");
        }
    }
}
