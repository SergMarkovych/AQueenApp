namespace AQueen.App.Engine.ModelGateway;

// ADR-0024 D3: the owner's persisted User environment (HKCU\Environment on Windows), where
// the legacy ledger key lives. Only the owner-run ledger-key command uses it; tests use an
// in-memory stand-in so they never touch the real User environment.
public interface IUserEnvironmentVariables
{
    string Get(string name);

    void Remove(string name);
}

public sealed class UserEnvironmentVariables : IUserEnvironmentVariables
{
    public string Get(string name) => Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User);

    // Removes the HKCU value and broadcasts the change, so processes started afterwards do
    // not inherit it. Processes already running keep their copy until they restart.
    public void Remove(string name) => Environment.SetEnvironmentVariable(name, null, EnvironmentVariableTarget.User);
}
