using AQueen.Types.Ids;

namespace AQueen.App.Engine.Persistence;

// AB#832: signs outcome.json, which the ledger chain does not cover. The signature is
// over the exact bytes written, bound to the run id, and keyed by the ledger key: no
// second secret, and the same fail-closed behaviour when the key is not configured.
public interface IOutcomeSigner
{
    // Lowercase hex. Throws when no key is configured, as the ledger signer does.
    Task<string> SignAsync(Ulid runId, ReadOnlyMemory<byte> outcomeJson, CancellationToken ct);

    // Constant-time compare against SignAsync's value. Throws when no key is configured.
    Task<bool> VerifyAsync(Ulid runId, ReadOnlyMemory<byte> outcomeJson, string signature, CancellationToken ct);
}
