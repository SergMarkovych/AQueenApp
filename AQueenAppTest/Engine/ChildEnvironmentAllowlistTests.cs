using AQueen.App.Engine.Runtime;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#831: a child that runs repo code inherits only allowlisted host variables, and an
    // allowlisted name is still dropped when it is secret-shaped. One test starts
    // `cmd /c set` (`env` off Windows) through the process launcher to read a real child's
    // environment.
    [TestClass]
    public class ChildEnvironmentAllowlistTests
    {
        [TestMethod]
        [DataRow("Path")]
        [DataRow("PATHEXT")]
        [DataRow("SystemRoot")]
        [DataRow("SYSTEMROOT")]
        [DataRow("windir")]
        [DataRow("ComSpec")]
        [DataRow("TMP")]
        [DataRow("TMPDIR")]
        [DataRow("HOME")]
        [DataRow("APPDATA")]
        [DataRow("LOCALAPPDATA")]
        [DataRow("ProgramFiles")]
        [DataRow("ProgramFiles(x86)")]
        [DataRow("PROCESSOR_ARCHITECTURE")]
        [DataRow("NUMBER_OF_PROCESSORS")]
        [DataRow("LANG")]
        [DataRow("LC_ALL")]
        [DataRow("PSModulePath")]
        [DataRow("ALLUSERSPROFILE")]
        [DataRow("PUBLIC")]
        [DataRow("DriverData")]
        [DataRow("PSModuleAnalysisCachePath")]
        [DataRow("DOTNET_HOST_PATH")]
        [DataRow("DOTNET_gcServer")]
        public void Scrub_AllowlistedName_Kept(string name)
        {
            // Retrieve
            var environment = Environment(name);

            // Capture
            var removed = ChildEnvironmentTests.Withhold(environment);

            // Assert
            Assert.AreEqual(0, removed.Count);
            Assert.IsTrue(environment.ContainsKey(name));
        }

        // A host variable nobody listed is not inherited, secret-shaped or not.
        [TestMethod]
        [DataRow("MY_NEW_SERVICE_KEY_VALUE")]
        [DataRow("FOO_BAR")]
        [DataRow("MY_PATH")]
        [DataRow("LD_LIBRARY_PATH")]
        [DataRow("MSBuildExtensionsPath")]
        [DataRow("AQUEEN_RUNS_ROOT")]
        [DataRow("ConnectionStrings__Default")]
        public void Scrub_UnlistedName_Removed(string name)
        {
            // Retrieve
            var environment = Environment(name, "PATH");

            // Capture
            var removed = ChildEnvironmentTests.Withhold(environment);

            // Assert
            CollectionAssert.AreEqual(new[] { name }, removed.ToArray());
            Assert.IsFalse(environment.ContainsKey(name));
            Assert.IsTrue(environment.ContainsKey("PATH"));
        }

        // An allowlisted name or prefix is still checked against the secret rules.
        [TestMethod]
        [DataRow("DOTNET_MY_SECRET")]
        [DataRow("ASPNETCORE_Kestrel__Certificates__Default__Password")]
        [DataRow("PROCESSOR_API_KEY")]
        [DataRow("LC_TOKEN")]
        public void Scrub_AllowlistedNameWithSecretPattern_Removed(string name)
        {
            // Retrieve
            var environment = Environment(name, "PATH");

            // Capture
            var removed = ChildEnvironmentTests.Withhold(environment);

            // Assert
            CollectionAssert.AreEqual(new[] { name }, removed.ToArray());
            Assert.IsTrue(environment.ContainsKey("PATH"));
        }

        // The host reads DOTNET_ / ASPNETCORE_ names as configuration, so a prefixed
        // configuration section (any "__" or ":" after the prefix) is not inherited.
        [TestMethod]
        [DataRow("DOTNET_ConnectionStrings__Redis")]
        [DataRow("ASPNETCORE_ConnectionStrings__Default")]
        [DataRow("DOTNET_ConnectionStrings:Redis")]
        [DataRow("ASPNETCORE_ConnectionStrings:Default")]
        public void Scrub_PrefixedConfigurationSection_Removed(string name)
        {
            // Retrieve
            var environment = Environment(name, "PATH");

            // Capture
            var removed = ChildEnvironmentTests.Withhold(environment);

            // Assert
            CollectionAssert.AreEqual(new[] { name }, removed.ToArray());
            Assert.IsTrue(environment.ContainsKey("PATH"));
        }

        [TestMethod]
        public void ProcessLauncher_BuildEnvironment_DropsUnlistedName_KeepsPath()
        {
            // Retrieve
            var launch = ProcessLaunch.ForCommand("dotnet test", Path.GetTempPath(), TimeSpan.FromMinutes(1)) with
            {
                Environment = new Dictionary<string, string> { ["FOO_BAR"] = "1", ["PATH"] = "p" },
            };

            // Capture
            var environment = ProcessLauncher.BuildEnvironment(launch);

            // Assert
            Assert.IsFalse(environment.ContainsKey("FOO_BAR"));
            Assert.IsTrue(environment.ContainsKey("PATH"));
        }

        // A real child started through the launcher. cmd.exe adds PROMPT to its own
        // environment when it is missing; the launcher sets its build-server switches after
        // the withholding. AB#853: the planted names go into the launch's own Environment
        // (the host's plus the planted, withheld by the same filter) rather than the
        // process environment, which parallel tests and test hosts would read.
        [TestMethod]
        public async Task ProcessLauncher_RealChild_SeesOnlyAllowlistedNames()
        {
            // Retrieve
            var id = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
            var unlisted = $"AQT_{id}_FOO_BAR";
            var secret = $"AQT_{id}_ApiKey";
            var dotNet = $"DOTNET_AQT_{id}";
            var nuGet = $"NUGET_AQT_{id}_TOKEN";
            var configurationSection = $"DOTNET_ConnectionStrings__AQT{id}";
            var aspNetConfigurationSection = $"ASPNETCORE_ConnectionStrings__AQT{id}";
            string[] planted = [unlisted, secret, dotNet, nuGet, configurationSection, aspNetConfigurationSection];
            var hostEnvironment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (System.Collections.DictionaryEntry entry in System.Environment.GetEnvironmentVariables())
            {
                if (entry.Key is string name && entry.Value is string value)
                {
                    hostEnvironment[name] = value;
                }
            }

            foreach (var name in planted)
            {
                hostEnvironment[name] = "1";
            }

            var launcher = new ProcessLauncher(ProcessContainment.ForCurrentPlatform());

            // Capture
            var outcome = await launcher.RunAsync(
                ProcessLaunch.ForCommand(OperatingSystem.IsWindows() ? "cmd /c set" : "env", Path.GetTempPath(), TimeSpan.FromSeconds(60)) with
                {
                    Environment = hostEnvironment,
                },
                CancellationToken.None);
            var seen = outcome.Stdout
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Where(line => line.IndexOf('=', StringComparison.Ordinal) > 0)
                .Select(line => line[..line.IndexOf('=', StringComparison.Ordinal)])
                .ToList();
            var unexpected = seen
                .Where(name => !string.Equals(name, "PROMPT", StringComparison.OrdinalIgnoreCase))
                .Where(name => !ProcessLauncher.BuildServerOverrides.ContainsKey(name))
                .Where(name => !ChildEnvironment.IsInherited(name))
                .ToList();

            // Assert
            Assert.AreEqual(0, outcome.ExitCode, outcome.Stderr);
            Assert.IsTrue(seen.Exists(name => string.Equals(name, "PATH", StringComparison.OrdinalIgnoreCase)), "PATH must survive");
            CollectionAssert.Contains(seen, dotNet);
            CollectionAssert.Contains(seen, nuGet);
            CollectionAssert.DoesNotContain(seen, unlisted);
            CollectionAssert.DoesNotContain(seen, secret);
            CollectionAssert.DoesNotContain(seen, configurationSection);
            CollectionAssert.DoesNotContain(seen, aspNetConfigurationSection);
            Assert.AreEqual(0, unexpected.Count, "not allowlisted: " + string.Join(", ", unexpected));
        }

        private static Dictionary<string, string> Environment(params string[] names)
            => names.ToDictionary(name => name, _ => "x", StringComparer.OrdinalIgnoreCase);
    }
}
