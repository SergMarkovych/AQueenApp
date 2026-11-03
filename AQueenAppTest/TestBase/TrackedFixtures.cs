using System.ComponentModel;
using System.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.TestBase
{
    // AB#855: a test works on a temp copy of a fixture (SampleProjectCopy.Create), never on
    // tests/Fixtures in place. A run killed mid-test used to leave SampleProject patched, and the
    // next run read the patched file as the original. git is the witness: anything it reports
    // under tests/Fixtures is a tracked fixture that changed or a file left beside one.
    internal static class TrackedFixtures
    {
        internal const string Pathspec = "tests/Fixtures";

        // No hooks, no fsmonitor daemon and no optional index.lock, so the probe changes nothing;
        // untracked files are listed whatever status.showUntrackedFiles is in the user's config.
        private static readonly string[] StatusArgs =
        [
            "--no-optional-locks", "-c", "core.hooksPath=", "-c", "core.fsmonitor=false",
            "status", "--porcelain", "--untracked-files=all", "--", Pathspec,
        ];

        internal static FixtureStatus Probe()
        {
            var root = RepoRoot();
            if (root is null)
            {
                return FixtureStatus.Unavailable("the repo root (AQueenApp.slnx) is not above the test base directory");
            }

            var psi = new ProcessStartInfo("git") { WorkingDirectory = root, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in StatusArgs)
            {
                psi.ArgumentList.Add(arg);
            }

            try
            {
                using var process = Process.Start(psi);
                var output = process.StandardOutput.ReadToEnd();
                var error = process.StandardError.ReadToEnd();
                process.WaitForExit();
                return process.ExitCode == 0
                    ? FixtureStatus.Read(output.TrimEnd())
                    : FixtureStatus.Unavailable($"git status exited {process.ExitCode}: {error.Trim()}");
            }
            catch (Win32Exception ex)
            {
                return FixtureStatus.Unavailable($"git could not be started: {ex.Message}");
            }
        }

        internal static string DirtyMessage(string changes) =>
            $"A test changed {Pathspec} in place or left files there (AB#855). Tests must patch a temp copy "
            + $"(SampleProjectCopy.Create). Revert or commit these, then rerun:\n{changes}";

        private static string RepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AQueenApp.slnx")))
            {
                dir = dir.Parent;
            }
            return dir?.FullName;
        }
    }

    internal sealed record FixtureStatus(bool IsAvailable, string Changes, string Reason)
    {
        public bool IsDirty => IsAvailable && Changes.Length > 0;

        public static FixtureStatus Read(string changes) => new(true, changes, null);

        public static FixtureStatus Unavailable(string reason) => new(false, string.Empty, reason);
    }

    [TestClass]
    public class TrackedFixturesTests
    {
        // Runs wherever it lands in the order, so it catches a fixture left dirty by an earlier,
        // aborted run. TestSecretRootCleanup's assembly cleanup repeats the check after the last test.
        [TestMethod]
        public void TrackedFixtures_HaveNoChangesOrLeftoverFiles()
        {
            var status = TrackedFixtures.Probe();
            if (!status.IsAvailable)
            {
                Assert.Inconclusive($"Cannot check {TrackedFixtures.Pathspec}: {status.Reason}");
            }

            Assert.AreEqual(string.Empty, status.Changes, TrackedFixtures.DirtyMessage(status.Changes));
        }
    }
}
