using System.Diagnostics;
using AQueen.App.Business.Run;
using AQueen.Types.Configurations;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Business.Run
{
    // AB#809: RunWorkspace:AllowedWorkingRoots enforcement against a real temp tree —
    // segment-boundary containment, traversal, Windows case-insensitivity, and a
    // junction under a root that points outside it.
    [TestClass]
    public class WorkingDirPolicyTests
    {
        private string _base;
        private string _root;
        private string _outside;
        private readonly List<string> _links = [];

        [TestInitialize]
        public void Setup()
        {
            _base = Path.Combine(Path.GetTempPath(), $"aqueen-wdp-{Guid.NewGuid():N}");
            _root = Path.Combine(_base, "root");
            _outside = Path.Combine(_base, "outside");
            Directory.CreateDirectory(Path.Combine(_root, "proj"));
            Directory.CreateDirectory(_outside);
        }

        [TestCleanup]
        public void Cleanup()
        {
            // Remove links first: a recursive delete of a tree holding a junction throws.
            foreach (var link in _links)
            {
                try { Directory.Delete(link); } catch (IOException) { }
            }

            try { Directory.Delete(_base, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public void IsAllowed_DirInsideRoot_Allowed()
        {
            // Retrieve
            var policy = PolicyFor(_root);

            // Capture
            var allowed = policy.IsAllowed(Path.Combine(_root, "proj"));

            // Assert
            Assert.IsTrue(allowed);
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void IsAllowed_RootItself_Allowed(bool trailingSeparator)
        {
            // Retrieve
            var policy = PolicyFor(_root);
            var workingDir = trailingSeparator ? _root + Path.DirectorySeparatorChar : _root;

            // Capture
            var allowed = policy.IsAllowed(workingDir);

            // Assert
            Assert.IsTrue(allowed);
        }

        [TestMethod]
        public void IsAllowed_SiblingSharingNamePrefix_Rejected()
        {
            // Retrieve — "root-other" starts with "root" but is not under it.
            var sibling = _root + "-other";
            Directory.CreateDirectory(sibling);
            var policy = PolicyFor(_root);

            // Capture
            var allowed = policy.IsAllowed(sibling);

            // Assert
            Assert.IsFalse(allowed);
        }

        [TestMethod]
        public void IsAllowed_DotDotTraversalOutOfRoot_Rejected()
        {
            // Retrieve — lexically starts with the root, normalises to a dir outside it.
            var policy = PolicyFor(_root);
            var traversal = Path.Combine(_root, "proj", "..", "..", "outside");

            // Capture
            var allowed = policy.IsAllowed(traversal);

            // Assert
            Assert.IsFalse(allowed);
        }

        [TestMethod]
        public void IsAllowed_CaseVariation_AllowedOnWindows()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("path comparison is case-insensitive only on Windows.");
            }

            // Retrieve
            var policy = PolicyFor(_root);

            // Capture
            var allowed = policy.IsAllowed(Path.Combine(_root, "proj").ToUpperInvariant());

            // Assert
            Assert.IsTrue(allowed);
        }

        [TestMethod]
        public void IsAllowed_JunctionUnderRootPointingOutside_Rejected()
        {
            // Retrieve — root/escape -> outside: lexically inside, physically outside.
            var link = Path.Combine(_root, "escape");
            Directory.CreateDirectory(Path.Combine(_outside, "sub"));
            CreateDirectoryLinkOrInconclusive(link, _outside);
            var policy = PolicyFor(_root);

            // Capture
            var allowed = policy.IsAllowed(link);
            var allowedBelowLink = policy.IsAllowed(Path.Combine(link, "sub"));

            // Assert
            Assert.IsFalse(allowed, "a junction under the root that resolves outside it must be rejected");
            Assert.IsFalse(allowedBelowLink, "a dir whose ANCESTOR is such a junction must be rejected too");
        }

        [TestMethod]
        public void IsAllowed_JunctionUnderRootPointingInside_Allowed()
        {
            // Retrieve — root/alias -> root/proj: the resolved path stays inside.
            var link = Path.Combine(_root, "alias");
            CreateDirectoryLinkOrInconclusive(link, Path.Combine(_root, "proj"));
            var policy = PolicyFor(_root);

            // Capture
            var allowed = policy.IsAllowed(link);

            // Assert
            Assert.IsTrue(allowed, "a link that resolves inside the root must not be rejected");
        }

        [TestMethod]
        public void Evaluate_MissingDirInsideRoot_IsNotFound()
        {
            // Retrieve
            var policy = PolicyFor(_root);
            var missing = Path.Combine(_root, "not-created");

            // Capture
            var verdict = policy.Evaluate(missing);

            // Assert — inside but absent: not allowed, and reported as missing.
            Assert.AreEqual(WorkingDirVerdict.NotFound, verdict);
            Assert.IsFalse(policy.IsAllowed(missing));
        }

        [TestMethod]
        public void Evaluate_MissingDirOutsideRoots_IsOutsideRoots()
        {
            // Retrieve
            var policy = PolicyFor(_root);

            // Capture
            var verdict = policy.Evaluate(Path.Combine(_outside, "not-created"));

            // Assert — containment is decided before existence, so no existence oracle.
            Assert.AreEqual(WorkingDirVerdict.OutsideRoots, verdict);
        }

        [TestMethod]
        public void Evaluate_NoRootsConfigured_MissingDir_IsNotFound()
        {
            // Retrieve
            var policy = new WorkingDirPolicy(Options.Create(new RunWorkspaceOptions()), StubWorkingDirPolicy.TestRunsRoot);

            // Capture
            var verdict = policy.Evaluate(Path.Combine(_outside, "not-created"));

            // Assert
            Assert.AreEqual(WorkingDirVerdict.NotFound, verdict);
        }

        [TestMethod]
        public void IsAllowed_NoRootsConfigured_AllowsAnyDirectory()
        {
            // Retrieve
            var policy = new WorkingDirPolicy(Options.Create(new RunWorkspaceOptions()), StubWorkingDirPolicy.TestRunsRoot);

            // Capture
            var enforced = policy.IsEnforced;
            var allowed = policy.IsAllowed(_outside);

            // Assert
            Assert.IsFalse(enforced);
            Assert.IsTrue(allowed);
        }

        [TestMethod]
        public void ResolveRealPath_ColonSegment_IsNull()
        {
            // Retrieve — Path.Combine(parent, "a:b") would return the drive-relative "a:b",
            // the same key for every folder that ends in that segment.
            var policy = PolicyFor(_root);
            var colonDir = Path.Combine(_root, "proj") + Path.DirectorySeparatorChar + "a:b";
            var otherColonDir = _outside + Path.DirectorySeparatorChar + "a:b";

            // Capture
            var real = policy.ResolveRealPath(colonDir);
            var otherReal = policy.ResolveRealPath(otherColonDir);
            var overlap = policy.EvaluateRunsRootOverlap(colonDir);

            // Assert
            Assert.IsNull(real, $"a ':' segment after the drive root must not resolve: {real}");
            Assert.IsNull(otherReal, $"a ':' segment after the drive root must not resolve: {otherReal}");
            Assert.AreEqual(RunsRootOverlap.Unresolvable, overlap);
        }

        [TestMethod]
        public void IsAllowed_ColonSegmentUnderRoot_Rejected()
        {
            // Retrieve
            var policy = PolicyFor(_root);

            // Capture
            var verdict = policy.Evaluate(Path.Combine(_root, "proj") + Path.DirectorySeparatorChar + "a:b");

            // Assert
            Assert.AreEqual(WorkingDirVerdict.OutsideRoots, verdict);
        }

        [TestMethod]
        public void IsAllowed_StreamSuffixOnJunctionPointingOutside_Rejected()
        {
            // Retrieve — root/escape -> outside, named through its index stream, which hides
            // the link from LinkTarget.
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("NTFS streams exist only on Windows.");
            }

            var link = Path.Combine(_root, "escape");
            CreateDirectoryLinkOrInconclusive(link, _outside);
            var policy = PolicyFor(_root);

            // Capture
            var allowed = policy.IsAllowed(link + "::$INDEX_ALLOCATION");
            var real = policy.ResolveRealPath(link + "::$INDEX_ALLOCATION");

            // Assert
            Assert.IsFalse(allowed, "a stream suffix must not hide a junction that resolves outside the root");
            Assert.IsNull(real);
        }

        private static WorkingDirPolicy PolicyFor(params string[] roots)
            => new(Options.Create(new RunWorkspaceOptions { AllowedWorkingRoots = [.. roots] }), StubWorkingDirPolicy.TestRunsRoot);

        // Symbolic links need Developer Mode/admin on Windows; a directory junction does
        // not, so fall back to `mklink /J`. Inconclusive (never a silent pass) when
        // neither can be created here.
        private void CreateDirectoryLinkOrInconclusive(string link, string target)
        {
            _links.Add(link);
            try
            {
                Directory.CreateSymbolicLink(link, target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                if (!OperatingSystem.IsWindows())
                {
                    Assert.Inconclusive($"symlink could not be created here: {ex.GetType().Name}");
                }

                var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using var process = Process.Start(psi);
                process.WaitForExit();
            }

            if (new DirectoryInfo(link).LinkTarget is null)
            {
                Assert.Inconclusive("neither a symlink nor a junction could be created here.");
            }
        }
    }
}
