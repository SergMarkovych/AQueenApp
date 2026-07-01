using System.Security.Cryptography;
using System.Text;
using AQueen.App.Engine.ModelGateway;

namespace AQueen.App.Engine.Persistence;

// AB#754: HMAC-SHA256 chain signer keyed by a secret resolved via ISecretProvider.
// The key is resolved LAZILY on the first sign (never at construction), so building
// the DI graph does not require the secret to be present — only writing/verifying a
// chained ledger does. Fail-closed: a missing or empty key throws at the write path
// (SignAsync), so a security-relevant ledger is never written unchained.
//
// Boundary note (docs/03-runtime-security.md §7.2 says only the Model Gateway resolves
// ISecretProvider): AB#754 deliberately extends that to the ledger signer, the second
// legitimate secret consumer. The key name is distinct from any model credential.
public sealed class HmacLedgerChainSigner : ILedgerChainSigner
{
    public const string KeyName = "AQUEEN_LEDGER_HMAC_KEY";

    private readonly ISecretProvider _secrets;
    private byte[]? _keyBytes;

    public HmacLedgerChainSigner(ISecretProvider secrets)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        _secrets = secrets;
    }

    public string GenesisSeed => "aqueen-ledger-genesis-v1";

    public async Task<string> SignAsync(string prevHash, ReadOnlyMemory<byte> canonicalPayload, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(prevHash);
        var key = await GetKeyAsync(ct).ConfigureAwait(false);

        var prefix = Encoding.UTF8.GetBytes(prevHash);
        var buffer = new byte[prefix.Length + canonicalPayload.Length];
        prefix.CopyTo(buffer, 0);
        canonicalPayload.Span.CopyTo(buffer.AsSpan(prefix.Length));

        var hash = HMACSHA256.HashData(key, buffer);
        return Convert.ToHexStringLower(hash);
    }

    private async Task<byte[]> GetKeyAsync(CancellationToken ct)
    {
        // Not cached across a failure: a missing key keeps failing loud on every write.
        if (_keyBytes is { } cached)
        {
            return cached;
        }

        var key = await _secrets.GetSecretAsync(KeyName, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(key))
        {
            throw new InvalidOperationException(
                $"Ledger HMAC key '{KeyName}' is not configured. Refusing to write or verify an "
                + "unchained ledger for a tamper-evidence feature (fail-closed). Set the secret and retry.");
        }

        return _keyBytes = Encoding.UTF8.GetBytes(key);
    }
}
