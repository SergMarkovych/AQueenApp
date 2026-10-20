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
