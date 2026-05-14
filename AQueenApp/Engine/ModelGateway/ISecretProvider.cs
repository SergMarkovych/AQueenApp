namespace AQueen.App.Engine.ModelGateway;

// Only the ModelGateway resolves this. No other component takes a dependency
// on ISecretProvider — see docs/03-runtime-security.md §7.2.
public interface ISecretProvider
{
    Task<string> GetSecretAsync(string name, CancellationToken ct);
}
