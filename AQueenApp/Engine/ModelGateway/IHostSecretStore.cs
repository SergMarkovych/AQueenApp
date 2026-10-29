namespace AQueen.App.Engine.ModelGateway;

// ADR-0024 D3: secrets only the host identity can read. Reached only through
// HostSecretProvider and the owner-run ledger-key command.
public interface IHostSecretStore
{
    // Where the store lives, for operator messages. Never a secret value.
    string Location { get; }

    // True when an entry exists. Does not decrypt it.
    bool Contains(string name);

    // The stored value, or null when there is no entry.
    Task<string> ReadAsync(string name, CancellationToken ct);

    Task WriteAsync(string name, string value, CancellationToken ct);

    // Writes the entry only when there is none, atomically: true when this call created it,
    // false when it already existed (left unchanged).
    Task<bool> CreateAsync(string name, string value, CancellationToken ct);

    Task RemoveAsync(string name, CancellationToken ct);
}
