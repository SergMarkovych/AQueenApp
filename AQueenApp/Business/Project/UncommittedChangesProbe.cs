using System.ComponentModel;
using AQueen.App.Business.Run;
using AQueen.App.Engine.Runtime;
using Microsoft.Extensions.Logging;

namespace AQueen.App.Business.Project
{
    // AB#857: whether a folder has changes git has not committed (staged, unstaged or
    // untracked), for the New task dialog's warning. Null when it cannot tell: not inside
    // a git work tree, git missing, or git too slow.
    public interface IUncommittedChangesProbe
    {
        Task<bool?> HasUncommittedChangesAsync(string workingDir, CancellationToken ct);
    }

    // One read-only `git status` through HostGit (AB#850): repo-controlled config (hooks,
    // fsmonitor, filter drivers) never runs, and git starts through the process launcher.
    // --ignore-submodules=dirty for the reason HostGit names. Singleton: stateless.
    public sealed class UncommittedChangesProbe(ILogger<UncommittedChangesProbe> logger, IProcessLauncher launcher = null) : IUncommittedChangesProbe
    {
        internal static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(10);

        private readonly IProcessLauncher _launcher = launcher ?? ProcessLauncher.Shared;

        public async Task<bool?> HasUncommittedChangesAsync(string workingDir, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(workingDir) || !Directory.Exists(workingDir))
            {
                return null;
            }

            try
            {
                var status = await HostGit.RunAsync(
                        _launcher,
                        workingDir,
                        ["status", "--porcelain=v1", "-z", "--untracked-files=normal", "--ignore-submodules=dirty", "--", "."],
                        GitTimeout,
                        ct)
                    .ConfigureAwait(false);
                return status is null ? null : status.Length > 0;
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or IOException)
            {
                logger.LogWarning(ex, "Could not read the git status of {WorkingDir}.", LogText.Escape(workingDir));
                return null;
            }
        }
    }
}
