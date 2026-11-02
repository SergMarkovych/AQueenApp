using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AQueen.App.Engine.Runtime;

// AB#892 (ADR-0025 D1): every test process the feature proof starts (each red, green and coverage
// run) gets a fresh, empty directory under one host-created root (ProofScratchOptions). TEMP, TMP
// and TMPDIR point at its temp folder and DOTNET_CLI_HOME at its dotnet-home folder, set through
// the launch's EnvironmentOverrides (after the AB#831 scrub; what a child inherits is unchanged),
// so what one run left in its temp folder or CLI home is not there for the next. The profile
// (USERPROFILE, APPDATA, LOCALAPPDATA, HOME) is not redirected: NuGet reads its config, feed
// credentials and global packages folder from there, and these runs pass --no-build, which
// implies --no-restore. Known folders read through Environment.GetFolderPath and the registry
// are not redirected either; running the red half 2 or 3 times (FeatureProof) is the guard there.
// The directory is deleted when its process is done; a file still locked is retried briefly,
// then left and logged. Cleanup never changes or fails a verdict.
internal sealed class ProofScratch
{
    internal static readonly IReadOnlyList<TimeSpan> DefaultDeleteRetryDelays =
        [TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(600)];

    private readonly string _root;
    private readonly ILogger _logger;
    private readonly IReadOnlyList<TimeSpan> _deleteRetryDelays;

    // root: where the per-process directories are made (created on first use).
    public ProofScratch(string root, ILogger logger)
        : this(root, logger, DefaultDeleteRetryDelays)
    {
    }

    internal ProofScratch(string root, ILogger logger, IReadOnlyList<TimeSpan> deleteRetryDelays)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentNullException.ThrowIfNull(deleteRetryDelays);
        _root = root;
        _logger = logger ?? NullLogger.Instance;
        _deleteRetryDelays = deleteRetryDelays;
    }

    private ProofScratch()
    {
        _logger = NullLogger.Instance;
        _deleteRetryDelays = [];
    }

    // No scratch directory and no overrides: the child gets the host's TEMP and CLI home. Tests
    // only, to show what the stable-red check catches on its own.
    internal static ProofScratch None { get; } = new();

    public string Root => _root;

    // A fresh directory for one process; false with why not when it cannot be made.
    public bool TryOpen(out ProofScratchLease lease, out string failure)
    {
        lease = null;
        failure = null;
        if (_root is null)
        {
            lease = new ProofScratchLease(null, null, _logger, _deleteRetryDelays);
            return true;
        }
        if (!Path.IsPathFullyQualified(_root))
        {
            failure = $"the scratch root '{_root}' is not an absolute path";
            return false;
        }

        var directory = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        var temp = Path.Combine(directory, "temp");
        var cliHome = Path.Combine(directory, "dotnet-home");
        try
        {
            Directory.CreateDirectory(temp);
            Directory.CreateDirectory(cliHome);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            failure = $"a scratch directory could not be made under '{_root}': {ex.Message}";
            return false;
        }

        var overrides = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["TEMP"] = temp,
            ["TMP"] = temp,
            ["TMPDIR"] = temp,
            ["DOTNET_CLI_HOME"] = cliHome,
            ["DOTNET_NOLOGO"] = "1",
            ["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1",

            // A fresh CLI home is a first run each time: no ASP.NET Core dev certificate (it would
            // go into the user's certificate store) and no workload integrity check.
            ["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false",
            ["DOTNET_SKIP_WORKLOAD_INTEGRITY_CHECK"] = "true",
        };
        lease = new ProofScratchLease(directory, overrides, _logger, _deleteRetryDelays);
        return true;
    }
}

// One process's scratch directory. Overrides: null when there is no scratch (ProofScratch.None).
internal sealed class ProofScratchLease(
    string directory,
    IReadOnlyDictionary<string, string> overrides,
    ILogger logger,
    IReadOnlyList<TimeSpan> deleteRetryDelays) : IAsyncDisposable
{
    public string Directory { get; } = directory;

    public IReadOnlyDictionary<string, string> Overrides { get; } = overrides;

    public async ValueTask DisposeAsync()
    {
        if (Directory is null)
        {
            return;
        }

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                System.IO.Directory.Delete(Directory, recursive: true);
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= deleteRetryDelays.Count)
                {
                    logger.LogWarning(ex, "AB#892: the proof scratch directory {Directory} could not be deleted and was left behind.", Directory);
                    return;
                }

                await Task.Delay(deleteRetryDelays[attempt]).ConfigureAwait(false);
            }
        }
    }
}
