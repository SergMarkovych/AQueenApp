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

        [TestMethod]
        public void ScrubSensitiveEnv_NullSafe()
        {
            ClaudeCliProcess.ScrubSensitiveEnv(null!);
        }
    }
}
