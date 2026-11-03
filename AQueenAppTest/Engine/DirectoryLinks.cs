using System.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // Symbolic links need Developer Mode/admin on Windows; a directory junction does not,
    // so fall back to `mklink /J`. Inconclusive (never a silent pass) when neither can be
    // created here.
    internal static class DirectoryLinks
    {
        // A recursive delete of a tree holding a junction throws, so remove links first.
        public static void DeleteLinksUnder(string root)
        {
            if (!Directory.Exists(root))
            {
                return;
            }
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                foreach (var dir in Directory.EnumerateDirectories(pending.Pop()))
                {
                    if (new DirectoryInfo(dir).LinkTarget is null)
                    {
                        pending.Push(dir);
                        continue;
                    }
                    try { Directory.Delete(dir); } catch (IOException) { }
                }
            }
        }

        // Hides `link` from a stat by the current user: deny reading the link's own
        // attributes (/L) and listing its parent. Dispose restores both ACLs so the
        // tree can be deleted. Inconclusive when the denial does not take effect here.
        public static IDisposable DenyStatOrInconclusive(string parent, string link, string probeFile)
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("ACL-based stat denial is Windows-only.");
            }

            var restore = new AclRestore(parent, link);
            Icacls($"\"{link}\" /L /deny \"{Environment.UserName}:(RA,REA)\"");
            Icacls($"\"{parent}\" /deny \"{Environment.UserName}:(RD)\"");
            if (Directory.Exists(link) || !File.Exists(probeFile))
            {
                restore.Dispose();
                Assert.Inconclusive("the link could not be hidden from a stat here.");
            }
            return restore;
        }

        private static void Icacls(string args)
        {
            var psi = new ProcessStartInfo("icacls.exe", args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var process = Process.Start(psi);
            process.WaitForExit();
        }

        private sealed class AclRestore(string parent, string link) : IDisposable
        {
            public void Dispose()
            {
                Icacls($"\"{parent}\" /reset");
                Icacls($"\"{link}\" /L /reset");
            }
        }

        public static void CreateOrInconclusive(string link, string target)
        {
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
