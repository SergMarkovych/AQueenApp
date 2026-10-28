using System.Security.Cryptography;
using System.Text;
using AQueen.Types;

namespace AQueen.Helper
{
    /// <summary>
    /// AB#862: reads the API token from the AQueen host-only secret store
    /// (<c>%LOCALAPPDATA%\AQueen\secrets</c>), where the host creates it on its first start.
    /// The read side of the host's DPAPI store format: one file per secret, DPAPI CurrentUser
    /// scope, the secret name as entropy. Works only for the Windows user the host runs as.
    /// Read on every call, so a rotated token is picked up without a restart; null when the
    /// host has not created one yet, or off Windows.
    /// </summary>
    public sealed class HostSecretStoreApiTokenSource : IApiTokenSource
    {
        private const string FileExtension = ".dpapi";
        private const string EntropyPrefix = "aqueen-host-secret-v1:";

        private static string s_testDirectory;

        private readonly string _directory;

        public HostSecretStoreApiTokenSource()
            : this(DefaultDirectory)
        {
        }

        public HostSecretStoreApiTokenSource(string directory)
        {
            ArgumentException.ThrowIfNullOrEmpty(directory);
            if (!Path.IsPathFullyQualified(directory))
            {
                throw new ArgumentException($"The host secret store directory must be an absolute path; got '{directory}'.", nameof(directory));
            }

            if (s_testDirectory is not null && IsUnder(directory, RealRoot))
            {
                throw new InvalidOperationException(
                    $"A test process must not read the real host secret store under {RealRoot}; use the test root {s_testDirectory}.");
            }

            _directory = directory;
        }

        /// <summary>The host's store, <c>%LOCALAPPDATA%\AQueen\secrets</c>.</summary>
        public static string DefaultDirectory => s_testDirectory ?? Path.Combine(RealRoot, "secrets");

        private static string RealRoot => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AQueen");

        // Test-process seam (AB#862), set once by the test assembly's module initializer, like
        // DpapiHostSecretStore.UseTestRoot. Internal: no consumer can set it.
        internal static void UseTestRoot(string directory)
        {
            ArgumentException.ThrowIfNullOrEmpty(directory);
            if (!Path.IsPathFullyQualified(directory) || IsUnder(directory, RealRoot))
            {
                throw new ArgumentException($"The test secret root must be an absolute path outside {RealRoot}; got '{directory}'.", nameof(directory));
            }

            s_testDirectory = directory;
        }

        public async Task<string> GetTokenAsync(CancellationToken ct)
        {
            var path = Path.Combine(_directory, ApiTokenContract.SecretName + FileExtension);
            if (!OperatingSystem.IsWindows() || !File.Exists(path))
            {
                return null;
            }

            var blob = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            var plaintext = HostSecretNativeMethods.Unprotect(blob, Encoding.UTF8.GetBytes(EntropyPrefix + ApiTokenContract.SecretName));
            try
            {
                return Encoding.UTF8.GetString(plaintext);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }

        private static bool IsUnder(string directory, string root)
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            return string.Equals(full, rootFull, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
    }
}
