using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace AQueen.App.Engine.ModelGateway;

// ADR-0024 D3: one file per secret, DPAPI CurrentUser scope, under a directory whose ACL
// grants the current user only, with inheritance cut (D:\Git's inherited Authenticated
// Users ACE never applies). Two locks: a blob copied to another account does not decrypt,
// and other accounts cannot read the file. The secret name is the DPAPI entropy, so a blob
// renamed to another secret's file does not decrypt either.
//
// Limit (ADR-0024 framing correction): code running as the SAME user can still decrypt
// it. Phase 3's separate run identity closes that.
//
// Windows only. Elsewhere the store is empty and a write throws, so the provider falls
// back to the environment variable (App Service keeps RunCodeIsolationAttested false).
public sealed class DpapiHostSecretStore : IHostSecretStore
{
    private const string FileExtension = ".dpapi";
    private const string EntropyPrefix = "aqueen-host-secret-v1:";

    private static string s_testDirectory;

    private readonly string _directory;

    public DpapiHostSecretStore(string directory)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        if (!Path.IsPathFullyQualified(directory))
        {
            throw new ArgumentException($"The host secret store directory must be an absolute path; got '{directory}'.", nameof(directory));
        }

        if (s_testDirectory is not null && IsUnder(directory, RealRoot))
        {
            throw new InvalidOperationException(
                $"A test process must not open the real host secret store under {RealRoot}; use the test root {s_testDirectory}.");
        }

        _directory = directory;
    }

    // %LOCALAPPDATA%\AQueen\secrets; in a test process, the per-process root UseTestRoot set.
    public static string DefaultDirectory => s_testDirectory ?? RealDefaultDirectory;

    internal static string RealDefaultDirectory => Path.Combine(RealRoot, "secrets");

    private static string RealRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AQueen");

    // AB#862: test-process seam, called once by the test assembly's module initializer before
    // any host is built. DefaultDirectory then points at the temp root, and a store aimed at
    // the real root throws. Internal: production has no way to set it.
    internal static void UseTestRoot(string directory)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        if (!Path.IsPathFullyQualified(directory) || IsUnder(directory, RealRoot))
        {
            throw new ArgumentException($"The test secret root must be an absolute path outside {RealRoot}; got '{directory}'.", nameof(directory));
        }

        s_testDirectory = directory;
    }

    private static bool IsUnder(string directory, string root)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        return string.Equals(full, rootFull, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    public string Location => _directory;

    public bool Contains(string name) => OperatingSystem.IsWindows() && File.Exists(PathFor(name));

    public async Task<string> ReadAsync(string name, CancellationToken ct)
    {
        var path = PathFor(name);
        if (!OperatingSystem.IsWindows() || !File.Exists(path))
        {
            return null;
        }

        var blob = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        var plaintext = DpapiNativeMethods.Unprotect(blob, Entropy(name));
        try
        {
            return Encoding.UTF8.GetString(plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public Task WriteAsync(string name, string value, CancellationToken ct) => WriteCoreAsync(name, value, overwrite: true, ct);

    // AB#862: the file appears atomically only if absent (a move without overwrite), so two
    // hosts creating the same secret at once cannot both win; the loser gets false.
    public Task<bool> CreateAsync(string name, string value, CancellationToken ct) => WriteCoreAsync(name, value, overwrite: false, ct);

    private async Task<bool> WriteCoreAsync(string name, string value, bool overwrite, CancellationToken ct)
    {
        var path = PathFor(name);
        ArgumentException.ThrowIfNullOrEmpty(value);
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("The host secret store uses DPAPI, which is Windows-only.");
        }

        EnsureHostOnlyDirectory();
        var plaintext = Encoding.UTF8.GetBytes(value);
        byte[] blob;
        try
        {
            blob = DpapiNativeMethods.Protect(plaintext, Entropy(name));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }

        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            var stream = new FileInfo(temp).Create(
                FileMode.CreateNew, FileSystemRights.Write | FileSystemRights.ReadPermissions, FileShare.None, 4096, FileOptions.None, HostOnlyFileSecurity());
            await using (stream.ConfigureAwait(false))
            {
                await stream.WriteAsync(blob, ct).ConfigureAwait(false);
            }

            try
            {
                File.Move(temp, path, overwrite);
            }
            catch (IOException) when (!overwrite && File.Exists(path))
            {
                return false;
            }

            return true;
        }
        finally
        {
            File.Delete(temp);
        }
    }

    public Task RemoveAsync(string name, CancellationToken ct)
    {
        var path = PathFor(name);
        ct.ThrowIfCancellationRequested();
        File.Delete(path);
        return Task.CompletedTask;
    }

    private string PathFor(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (!name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
        {
            throw new ArgumentException($"A host secret name may contain only ASCII letters, digits and '_'; got '{name}'.", nameof(name));
        }

        return Path.Combine(_directory, name + FileExtension);
    }

    private static byte[] Entropy(string name) => Encoding.UTF8.GetBytes(EntropyPrefix + name);

    [SupportedOSPlatform("windows")]
    private void EnsureHostOnlyDirectory()
    {
        var security = HostOnlyDirectorySecurity();
        var directory = new DirectoryInfo(_directory);
        if (directory.Exists)
        {
            directory.SetAccessControl(security);
            return;
        }

        var parent = Path.GetDirectoryName(_directory);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        security.CreateDirectory(_directory);
    }

    [SupportedOSPlatform("windows")]
    private static DirectorySecurity HostOnlyDirectorySecurity()
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            CurrentUser(), FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        return security;
    }

    [SupportedOSPlatform("windows")]
    private static FileSecurity HostOnlyFileSecurity()
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(CurrentUser(), FileSystemRights.FullControl, AccessControlType.Allow));
        return security;
    }

    [SupportedOSPlatform("windows")]
    private static SecurityIdentifier CurrentUser()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User ?? throw new InvalidOperationException("The current Windows identity has no user SID.");
    }
}
