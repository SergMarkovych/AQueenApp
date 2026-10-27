namespace AQueen.App.Engine.ModelGateway;

// ADR-0024 D3: the persisted environment scopes every new process inherits: User
// (HKCU\Environment on Windows), where the legacy ledger key lives, and Machine. The
// owner-run ledger-key command reads and deletes the User value; the strict startup guard
// reads both. Tests use an in-memory stand-in so they never touch the real scopes.
public interface IUserEnvironmentVariables
{
    string Get(string name);

    string GetMachine(string name);

    void Remove(string name);
}

public sealed class UserEnvironmentVariables : IUserEnvironmentVariables
{
    public string Get(string name) => Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User);

    public string GetMachine(string name) => Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.Machine);

    // Removes the HKCU value and broadcasts the change, so processes started afterwards do
    // not inherit it. Processes already running keep their copy until they restart.
    public void Remove(string name) => Environment.SetEnvironmentVariable(name, null, EnvironmentVariableTarget.User);
}
