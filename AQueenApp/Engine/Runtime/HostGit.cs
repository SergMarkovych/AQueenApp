using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace AQueen.App.Engine.Runtime;

// AB#850: the only way the host starts git. The working repo is agent-writable, and
// git runs programs named in repo config (core.fsmonitor, hooks, filter drivers) as
// the user that starts it. Repo-local config cannot be switched off, so command-scope
// overrides, which beat every repo file (config, config.worktree, includes), defeat it:
//   - core.fsmonitor=false, core.hooksPath=<null device>, core.untrackedCache=false,
//     diff.external=, core.pager=cat, protocol.file.allow=never,
//     safe.bareRepository=explicit (a planted bare repo in the dir is not discovered);
//   - --no-optional-locks and GIT_OPTIONAL_LOCKS=0: the index is never rewritten, so
//     post-index-change never fires;
//   - every filter driver the repo config names gets an empty clean/smudge/process and
//     required=false. git status runs the clean filter on stat-dirty files (verified on
//     git 2.52), so this is needed even for status. The names are read with
//     `git config`, which runs no repo program, and passed through GIT_CONFIG_KEY_n so
//     a name containing '=' cannot split. A config rewritten between the two calls is
//     the residual race.
// The host's GIT_* variables are dropped, system and global config are off
// (GIT_CONFIG_GLOBAL is the null device, so no host file can be tampered with), and
// host secrets are scrubbed as for every child.
//
// Not neutralised: textconv and diff drivers, merge drivers, checkout. Callers that
// diff, merge or check out must extend this first. A caller of status passes
// --ignore-submodules=dirty: a submodule is otherwise statused by a child git whose
// own filter names were never read here.
internal static class HostGit
{
    private const int MaxFilterDrivers = 64;

    private const string FilterSectionPrefix = "filter.";

    private static readonly string NullDevice = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";

    private static readonly string[] HardeningOptions =
    [
        "--no-optional-locks",
        "-c", "core.fsmonitor=false",
        "-c", "core.hooksPath=" + NullDevice,
        "-c", "core.untrackedCache=false",
        "-c", "diff.external=",
        "-c", "core.pager=cat",
        "-c", "protocol.file.allow=never",
        "-c", "safe.bareRepository=explicit",
    ];

    private static readonly (string Key, string Value)[] FilterDriverOverrides =
        [("clean", string.Empty), ("smudge", string.Empty), ("process", string.Empty), ("required", "false")];

    // Stdout of a git command that exited 0, else null (also when git is missing or the
    // repo names more filter drivers than can be neutralised). Throws
    // InvalidOperationException past the timeout; cancellation is rethrown.
    internal static async Task<string> RunAsync(string workingDir, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDir);
        ArgumentNullException.ThrowIfNull(arguments);
        if (arguments.Count == 0)
        {
            throw new ArgumentException("A git subcommand is required.", nameof(arguments));
        }

        var drivers = await FilterDriversAsync(workingDir, timeout, ct).ConfigureAwait(false);
        if (drivers is null)
        {
            return null;
        }

        var result = await StartAsync(CreateStartInfo(workingDir, arguments, drivers), arguments[0], timeout, ct).ConfigureAwait(false);
        return result is { ExitCode: 0 } ? result.Value.Output : null;
    }

    // Subsection names of every filter.<name>.<key> in the config git would read here.
    // Null when the read fails or the list is too long to pass. Exit 1 is "none set".
    private static async Task<IReadOnlyCollection<string>> FilterDriversAsync(string workingDir, TimeSpan timeout, CancellationToken ct)
    {
        string[] arguments = ["config", "--null", "--name-only", "--get-regexp", @"^filter\."];
        var result = await StartAsync(CreateStartInfo(workingDir, arguments, []), arguments[0], timeout, ct).ConfigureAwait(false);
        if (result is not { ExitCode: 0 or 1 } listed)
        {
            return null;
        }

        var drivers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in listed.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var keySeparator = name.LastIndexOf('.');
            if (name.StartsWith(FilterSectionPrefix, StringComparison.Ordinal) && keySeparator > FilterSectionPrefix.Length)
            {
                drivers.Add(name[FilterSectionPrefix.Length..keySeparator]);
            }
        }

        return drivers.Count > MaxFilterDrivers ? null : drivers;
    }

    private static ProcessStartInfo CreateStartInfo(string workingDir, IReadOnlyList<string> arguments, IReadOnlyCollection<string> filterDrivers)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var argument in HardeningOptions.Concat(arguments))
        {
            psi.ArgumentList.Add(argument);
        }

        var environment = psi.Environment;
        ChildEnvironment.Scrub(environment);
        foreach (var name in environment.Keys.Where(name => name.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            environment.Remove(name);
        }

        environment["GIT_CONFIG_NOSYSTEM"] = "1";
        environment["GIT_CONFIG_GLOBAL"] = NullDevice;
        environment["GIT_ATTR_NOSYSTEM"] = "1";
        environment["GIT_OPTIONAL_LOCKS"] = "0";
        environment["GIT_TERMINAL_PROMPT"] = "0";

        var index = 0;
        foreach (var driver in filterDrivers)
        {
            foreach (var (key, value) in FilterDriverOverrides)
            {
                environment[$"GIT_CONFIG_KEY_{index}"] = $"{FilterSectionPrefix}{driver}.{key}";
                environment[$"GIT_CONFIG_VALUE_{index}"] = value;
                index++;
            }
        }

        if (index > 0)
        {
            environment["GIT_CONFIG_COUNT"] = index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return psi;
    }

    private static async Task<GitResult?> StartAsync(ProcessStartInfo psi, string subcommand, TimeSpan timeout, CancellationToken ct)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutSource.CancelAfter(timeout);
        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Win32Exception)
        {
            return null;
        }

        var stdout = process.StandardOutput.ReadToEndAsync(timeoutSource.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeoutSource.Token);
        try
        {
            await process.WaitForExitAsync(timeoutSource.Token).ConfigureAwait(false);
            var output = await stdout.ConfigureAwait(false);
            await stderr.ConfigureAwait(false);
            return new GitResult(process.ExitCode, output);
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            if (ct.IsCancellationRequested)
            {
                throw;
            }

            throw new InvalidOperationException($"git {subcommand} did not finish within {timeout}.");
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // It exited meanwhile.
        }
    }

    private readonly record struct GitResult(int ExitCode, string Output);
}
