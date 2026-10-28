using System.ComponentModel;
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
// host secrets are scrubbed as for every child. git starts through the process launcher
// (AB#845), in a kill-on-close job like every other child.
//
// ADR-0025 Ship also commits and switches branches through here, so the options also turn
// off what those run: commit signing, signature verification on `log` / `show`
// (log.showSignature runs gpg.program on any signed commit it prints) and every signing
// program itself (gpg.program / gpg.ssh.program / gpg.x509.program emptied, so no signature
// path can start one), auto gc and maintenance, and submodule recursion (a child git whose
// filter names were never read here). Ship prints no patches, so textconv is never reached;
// it runs no network command, so core.sshCommand / askpass / credential helpers are not. A switch runs smudge filters (neutralised above) and post-checkout
// (hooks are off); it never merges, because Ship never passes --merge.
//
// Not neutralised: textconv and diff drivers, merge drivers. Callers that diff or merge
// must extend this first. A caller of status passes --ignore-submodules=dirty: a
// submodule is otherwise statused by a child git whose own filter names were never read
// here.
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
        "-c", "commit.gpgSign=false",
        "-c", "log.showSignature=false",
        "-c", "gpg.program=",
        "-c", "gpg.ssh.program=",
        "-c", "gpg.x509.program=",
        "-c", "gc.auto=0",
        "-c", "maintenance.auto=false",
        "-c", "submodule.recurse=false",
    ];

    private static readonly (string Key, string Value)[] FilterDriverOverrides =
        [("clean", string.Empty), ("smudge", string.Empty), ("process", string.Empty), ("required", "false")];

    // Stdout of a git command that exited 0, else null (also when git is missing or the
    // repo names more filter drivers than can be neutralised). Throws
    // InvalidOperationException past the timeout; cancellation is rethrown.
    internal static async Task<string> RunAsync(IProcessLauncher launcher, string workingDir, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct)
    {
        var result = await ExecuteAsync(launcher, workingDir, arguments, timeout, environment: null, ct).ConfigureAwait(false);
        return result is { ExitCode: 0 } ? result.Value.Output : null;
    }

    // As RunAsync, but any exit code is returned with stdout and stderr, for callers that
    // tell "no" (exit 1) from "failed" and show git's own reason. environment adds variables
    // after the scrub (e.g. GIT_AUTHOR_NAME); it cannot replace the hardening ones. Null when
    // git is missing or the filter drivers cannot be neutralised.
    internal static async Task<HostGitResult?> ExecuteAsync(IProcessLauncher launcher, string workingDir, IReadOnlyList<string> arguments, TimeSpan timeout, IReadOnlyDictionary<string, string> environment, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDir);
        ArgumentNullException.ThrowIfNull(arguments);
        if (arguments.Count == 0)
        {
            throw new ArgumentException("A git subcommand is required.", nameof(arguments));
        }

        var drivers = await FilterDriversAsync(launcher, workingDir, timeout, ct).ConfigureAwait(false);
        if (drivers is null)
        {
            return null;
        }

        var launch = CreateLaunch(workingDir, arguments, drivers, timeout);
        if (environment is { Count: > 0 })
        {
            var merged = new Dictionary<string, string>(environment, StringComparer.Ordinal);
            foreach (var (name, value) in launch.EnvironmentOverrides)
            {
                merged[name] = value;
            }

            launch = launch with { EnvironmentOverrides = merged };
        }

        var subcommand = arguments.FirstOrDefault(a => !a.StartsWith('-') && !a.Contains('=', StringComparison.Ordinal)) ?? arguments[0];
        return await StartAsync(launcher, launch, subcommand, ct).ConfigureAwait(false);
    }

    // ADR-0025 Ship writes with system and global config off, so the owner's line-ending and
    // identity settings (Git for Windows sets core.autocrlf=true in system config) would be
    // lost: a CRLF working tree would commit as whole-file CRLF rewrites, and a global
    // user.name would be ignored. Only these keys are read back, from the system then the
    // global file (global wins), with `git config --system|--global`, which reads that one
    // file (includes off) and runs no program. Repo config is never read here. The host's
    // GIT_CONFIG_GLOBAL / GIT_CONFIG_NOSYSTEM are honoured for this read only.
    internal const string HostConfigPattern = @"^(core\.(autocrlf|eol|safecrlf)|user\.(name|email))$";

    private const int MaxHostConfigValueLength = 256;

    private static readonly Dictionary<string, string[]> HostConfigValues = new(StringComparer.Ordinal)
    {
        ["core.autocrlf"] = ["true", "false", "input"],
        ["core.eol"] = ["lf", "crlf", "native"],
        ["core.safecrlf"] = ["true", "false", "warn"],
        ["user.name"] = null,
        ["user.email"] = null,
    };

    internal static async Task<IReadOnlyDictionary<string, string>> ReadHostConfigAsync(IProcessLauncher launcher, string workingDir, TimeSpan timeout, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(launcher);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        string[] scopes = string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GIT_CONFIG_NOSYSTEM")) ? ["--system", "--global"] : ["--global"];
        var hostGlobal = Environment.GetEnvironmentVariable("GIT_CONFIG_GLOBAL");
        foreach (var scope in scopes)
        {
            string[] arguments = ["config", scope, "--null", "--get-regexp", HostConfigPattern];
            var launch = CreateLaunch(workingDir, arguments, [], timeout);
            var environment = new Dictionary<string, string>(launch.EnvironmentOverrides, StringComparer.Ordinal);
            environment.Remove("GIT_CONFIG_NOSYSTEM");
            environment.Remove("GIT_CONFIG_GLOBAL");
            if (!string.IsNullOrEmpty(hostGlobal))
            {
                environment["GIT_CONFIG_GLOBAL"] = hostGlobal;
            }

            var result = await StartAsync(launcher, launch with { EnvironmentOverrides = environment }, arguments[0], ct).ConfigureAwait(false);
            if (result is not { ExitCode: 0 } listed)
            {
                continue;
            }

            foreach (var item in listed.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                var separator = item.IndexOf('\n', StringComparison.Ordinal);
                if (separator <= 0)
                {
                    continue;
                }

                var key = item[..separator].ToLowerInvariant();
                var value = item[(separator + 1)..].Trim();
                if (HostConfigValues.TryGetValue(key, out var allowed)
                    && value.Length > 0
                    && value.Length <= MaxHostConfigValueLength
                    && !value.Contains('\n', StringComparison.Ordinal)
                    && (allowed is null || allowed.Contains(value.ToLowerInvariant(), StringComparer.Ordinal)))
                {
                    values[key] = allowed is null ? value : value.ToLowerInvariant();
                }
            }
        }

        return values;
    }

    // Subsection names of every filter.<name>.<key> in the config git would read here.
    // Null when the read fails or the list is too long to pass. Exit 1 is "none set".
    private static async Task<IReadOnlyCollection<string>> FilterDriversAsync(IProcessLauncher launcher, string workingDir, TimeSpan timeout, CancellationToken ct)
    {
        string[] arguments = ["config", "--null", "--name-only", "--get-regexp", @"^filter\."];
        var result = await StartAsync(launcher, CreateLaunch(workingDir, arguments, [], timeout), arguments[0], ct).ConfigureAwait(false);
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

    // The launcher withholds the host's secrets and every GIT_* variable, then sets these.
    internal static ProcessLaunch CreateLaunch(string workingDir, IReadOnlyList<string> arguments, IReadOnlyCollection<string> filterDrivers, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(filterDrivers);
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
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

        return new ProcessLaunch
        {
            FileName = "git",
            ArgumentList = [.. HardeningOptions, .. arguments],
            WorkingDirectory = workingDir,
            Timeout = timeout,
            OutputEncoding = Encoding.UTF8,
            WithholdVariable = name => !ChildEnvironment.IsInherited(name) || name.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase),
            EnvironmentOverrides = environment,
        };
    }

    private static async Task<HostGitResult?> StartAsync(IProcessLauncher launcher, ProcessLaunch launch, string subcommand, CancellationToken ct)
    {
        ProcessOutcome outcome;
        try
        {
            outcome = await launcher.RunAsync(launch, ct).ConfigureAwait(false);
        }
        catch (Win32Exception)
        {
            return null;
        }

        if (outcome.TimedOut)
        {
            throw new InvalidOperationException($"git {subcommand} did not finish within {launch.Timeout}.");
        }

        return new HostGitResult(outcome.ExitCode, outcome.Stdout ?? string.Empty, outcome.Stderr ?? string.Empty);
    }
}

internal readonly record struct HostGitResult(int ExitCode, string Output, string Error);
