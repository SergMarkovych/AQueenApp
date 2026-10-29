using System.Buffers.Text;
using System.Security.Cryptography;
using AQueen.App.Engine.ModelGateway;
using AQueen.Types;

namespace AQueen.App.Authentication;

// AB#862: 32 random bytes, base64url, kept in the host-only secret store (ADR-0024 D3) under
// ApiTokenContract.SecretName. The first host start creates it (only if absent, so two hosts
// starting together agree on one token); later starts read it back, so
// AQueenHelper can read the same value. Deleting the secret and restarting rotates it. Read
// once per process and cached. Where the store cannot write (DPAPI is Windows-only, so on
// App Service) the token lives in memory for this process only, and the API refuses every
// caller that cannot read it. The value is never logged.
public sealed class HostApiToken(IHostSecretStore store, ILogger<HostApiToken> logger) : IApiToken, IDisposable
{
    private const int TokenBytes = 32;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private string _token;

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var token = Volatile.Read(ref _token);
        if (token is not null)
        {
            return token;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_token is null)
            {
                Volatile.Write(ref _token, await LoadOrCreateAsync(ct).ConfigureAwait(false));
            }

            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();

    internal static string NewToken()
    {
        Span<byte> bytes = stackalloc byte[TokenBytes];
        RandomNumberGenerator.Fill(bytes);
        try
        {
            return Base64Url.EncodeToString(bytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private async Task<string> LoadOrCreateAsync(CancellationToken ct)
    {
        var stored = await store.ReadAsync(ApiTokenContract.SecretName, ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(stored))
        {
            logger.LogInformation("API token: read from the host-only store at {Location}.", store.Location);
            return stored;
        }

        var created = NewToken();
        try
        {
            if (!await store.CreateAsync(ApiTokenContract.SecretName, created, ct).ConfigureAwait(false))
            {
                // Another host created it between our read and our write: use theirs.
                var winner = await store.ReadAsync(ApiTokenContract.SecretName, ct).ConfigureAwait(false);
                if (string.IsNullOrEmpty(winner))
                {
                    throw new InvalidOperationException(
                        $"The API token in the host-only store at {store.Location} was created by another host but cannot be read back.");
                }

                logger.LogInformation("API token: another host created it first; read from the host-only store at {Location}.", store.Location);
                return winner;
            }

            logger.LogInformation("API token: created in the host-only store at {Location}.", store.Location);
        }
        catch (PlatformNotSupportedException)
        {
            logger.LogWarning(
                "API token: the host-only store cannot be written on this platform, so the token is kept in memory for this process only; AQueenHelper cannot read it.");
        }

        return created;
    }
}
