using AQueen.App.Engine.Deliberation;
using AQueen.Types.Configurations;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    [TestClass]
    public class ScopeReferencesTests
    {
        [TestMethod]
        [DataRow("Also patch /Windows/System32/x", "/Windows/System32/x")]
        [DataRow("Also patch /windows/system32/drivers/etc/hosts", "/windows/system32/drivers/etc/hosts")]
        public void Collisions_WindowsRootOnNonSystemWorkingDrive_Flags(string intent, string token)
        {
            var workingDir = NonSystemDriveWorkingDir();

            var questions = ScopeReferences.Collisions(intent, workingDir, [], ContractCompilerOptions.DefaultAbsolutePathRoots);

            AssertFlagged(questions, token);
        }

        [TestMethod]
        [DataRow("Update /Program Files/Contoso/app.config too", "/Program Files/Contoso/app.config")]
        [DataRow("Update /Program Files (x86)/Contoso/app.config too", "/Program Files (x86)/Contoso/app.config")]
        [DataRow("Clear /ProgramData/Contoso/cache.bin first", "/ProgramData/Contoso/cache.bin")]
        public void Collisions_ProgramFilesRootOnNonSystemWorkingDrive_Flags(string intent, string token)
        {
            var workingDir = NonSystemDriveWorkingDir();

            var questions = ScopeReferences.Collisions(intent, workingDir, [], ContractCompilerOptions.DefaultAbsolutePathRoots);

            AssertFlagged(questions, token);
        }

        [TestMethod]
        [DataRow("Add a GET endpoint at /api/health that returns 200")]
        [DataRow("Make /v1/users/me return the caller's profile")]
        [DataRow("Expose /api/windows/status for the dashboard")]
        public void Collisions_RoutePathOnNonSystemWorkingDrive_DoesNotFlag(string intent)
        {
            var workingDir = NonSystemDriveWorkingDir();

            var questions = ScopeReferences.Collisions(intent, workingDir, [], ContractCompilerOptions.DefaultAbsolutePathRoots);

            Assert.AreEqual(0, questions.Count, string.Join(" | ", questions));
        }

        [TestMethod]
        [DataRow("Make GET /users/{id} return the user")]
        [DataRow("Make GET /users/:id return the user")]
        [DataRow("Add POST /api/projects/{projectId}/runs to start a run")]
        [DataRow("Add GET /Program Files/{name} as a demo route")]
        public void Collisions_RouteTemplate_DoesNotFlag(string intent)
        {
            var workingDir = NonSystemDriveWorkingDir();

            var questions = ScopeReferences.Collisions(intent, workingDir, [], ContractCompilerOptions.DefaultAbsolutePathRoots);

            Assert.AreEqual(0, questions.Count, string.Join(" | ", questions));
        }

        [TestMethod]
        public void Collisions_UsersFilePath_Flags()
        {
            var workingDir = NonSystemDriveWorkingDir();

            var questions = ScopeReferences.Collisions("Read /Users/alice/secrets.txt first", workingDir, [], ContractCompilerOptions.DefaultAbsolutePathRoots);

            AssertFlagged(questions, "/Users/alice/secrets.txt");
        }

        private static void AssertFlagged(IReadOnlyList<string> questions, string token)
        {
            Assert.IsTrue(questions.Any(q => q.Contains($"'{token}'", StringComparison.Ordinal)), string.Join(" | ", questions));
        }

        private static string NonSystemDriveWorkingDir()
        {
            if (!OperatingSystem.IsWindows())
            {
                return "/work/proj";
            }
            var systemDrive = char.ToUpperInvariant(Path.GetPathRoot(Environment.SystemDirectory)[0]);
            var drive = "QRZ".First(d => d != systemDrive);
            return $@"{drive}:\work\proj";
        }
    }
}
