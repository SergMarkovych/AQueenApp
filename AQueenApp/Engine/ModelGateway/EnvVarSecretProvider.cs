namespace AQueen.App.Engine.ModelGateway;

// v1 secret source. Looks up the named environment variable, fails fast on
// missing or empty. Phase 5+ adds OS-keychain / Key-Vault implementations
// behind the same interface.
public sealed class EnvVarSecretProvider : ISecretProvider
{
    public Task<string> GetSecretAsync(string name, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ct.ThrowIfCancellationRequested();

        var value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrEmpty(value))
        {
            throw new InvalidOperationException(
                $"Required secret '{name}' is missing or empty. Set the environment variable and retry.");
        }
        return Task.FromResult(value);
    }
}
