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

            _directory = directory;
        }

        public static string DefaultDirectory => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AQueen", "secrets");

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
    }
}
