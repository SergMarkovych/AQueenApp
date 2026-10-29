using AQueen.App.Engine.ModelGateway;

namespace AQueen.Tests.Mocks
{
    // ADR-0024 Phase 2: stands in for HKCU\Environment (and the Machine scope), so no test reads or writes the
    // owner's real User environment variables.
    internal sealed class InMemoryUserEnvironmentVariables : IUserEnvironmentVariables
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _machine = new(StringComparer.OrdinalIgnoreCase);

        public int RemoveCalls { get; private set; }

        public InMemoryUserEnvironmentVariables WithMachine(string name, string value)
        {
            _machine[name] = value;
            return this;
        }

        public string GetMachine(string name) => _machine.TryGetValue(name, out var value) ? value : null;

        public InMemoryUserEnvironmentVariables With(string name, string value)
        {
            _values[name] = value;
            return this;
        }

        public bool Has(string name) => _values.ContainsKey(name);

        public string Get(string name) => _values.TryGetValue(name, out var value) ? value : null;

        public void Remove(string name)
        {
            RemoveCalls++;
            _values.Remove(name);
        }
    }

    // A host secret store for the provider and guard logic, which does not depend on DPAPI.
    // Thread-safe, so concurrent host starts can share one (AB#862).
    internal sealed class InMemoryHostSecretStore : IHostSecretStore
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _values = new(StringComparer.Ordinal);

        public string Location => "in-memory";

        public InMemoryHostSecretStore With(string name, string value)
        {
            _values[name] = value;
            return this;
        }

        public bool Contains(string name) => _values.ContainsKey(name);

        public Task<string> ReadAsync(string name, CancellationToken ct)
            => Task.FromResult(_values.TryGetValue(name, out var value) ? value : null);

        public Task WriteAsync(string name, string value, CancellationToken ct)
        {
            _values[name] = value;
            return Task.CompletedTask;
        }

        public Task<bool> CreateAsync(string name, string value, CancellationToken ct)
            => Task.FromResult(_values.TryAdd(name, value));

        public Task RemoveAsync(string name, CancellationToken ct)
        {
            _values.TryRemove(name, out _);
            return Task.CompletedTask;
        }
    }
}
