using System.Buffers.Text;
using AQueen.App.Authentication;
using AQueen.App.Engine.ModelGateway;
using AQueen.Tests.Mocks;
using AQueen.Types;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#862: the API token is read once from the host-only store, or created there; where the
    // store cannot be written (DPAPI off Windows) it is kept in memory for the process.
    [TestClass]
    public class HostApiTokenTests
    {
        [TestMethod]
        public async Task StoredToken_IsReturnedUnchanged()
        {
            // Arrange
            using var token = new HostApiToken(new InMemoryHostSecretStore().With(ApiTokenContract.SecretName, "stored"), NullLogger<HostApiToken>.Instance);

            // Act
            var value = await token.GetAsync(CancellationToken.None);

            // Assert
            Assert.AreEqual("stored", value);
        }

        [TestMethod]
        public async Task StoreThatCannotWrite_KeepsOneTokenInMemory()
        {
            // Arrange
            using var token = new HostApiToken(new ReadOnlyStore(), NullLogger<HostApiToken>.Instance);

            // Act
            var first = await token.GetAsync(CancellationToken.None);
            var second = await token.GetAsync(CancellationToken.None);

            // Assert
            Assert.AreEqual(32, Base64Url.DecodeFromChars(first).Length);
            Assert.AreEqual(first, second);
        }

        [TestMethod]
        public async Task ConcurrentFirstStarts_AgreeOnOneToken()
        {
            // Arrange — two hosts, one store, neither finds a token.
            var inner = new InMemoryHostSecretStore();
            var store = new RacingStore(inner, racers: 2);
            using var first = new HostApiToken(store, NullLogger<HostApiToken>.Instance);
            using var second = new HostApiToken(store, NullLogger<HostApiToken>.Instance);

            // Act
            var tokens = await Task.WhenAll(first.GetAsync(CancellationToken.None), second.GetAsync(CancellationToken.None));

            // Assert
            Assert.AreEqual(tokens[0], tokens[1]);
            Assert.AreEqual(await inner.ReadAsync(ApiTokenContract.SecretName, CancellationToken.None), tokens[0]);
        }

        // The same race on the real DPAPI store (a temp directory): the file is created only if absent.
        [TestMethod]
        public async Task ConcurrentFirstStarts_OnTheDpapiStore_AgreeOnOneToken()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("DPAPI is Windows-only.");
            }

            var root = Directory.CreateTempSubdirectory("aqueen-apitoken-race-").FullName;
            try
            {
                // Arrange
                var directory = Path.Combine(root, "secrets");
                var store = new RacingStore(new DpapiHostSecretStore(directory), racers: 2);
                using var first = new HostApiToken(store, NullLogger<HostApiToken>.Instance);
                using var second = new HostApiToken(store, NullLogger<HostApiToken>.Instance);

                // Act
                var tokens = await Task.WhenAll(first.GetAsync(CancellationToken.None), second.GetAsync(CancellationToken.None));

                // Assert
                Assert.AreEqual(tokens[0], tokens[1]);
                Assert.AreEqual(await new DpapiHostSecretStore(directory).ReadAsync(ApiTokenContract.SecretName, CancellationToken.None), tokens[0]);
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch (IOException) { }
            }
        }

        [TestMethod]
        public void NewToken_IsFreshEachTime()
        {
            // Act
            var tokens = Enumerable.Range(0, 16).Select(_ => HostApiToken.NewToken()).ToHashSet(StringComparer.Ordinal);

            // Assert
            Assert.HasCount(16, tokens);
        }

        // Like DpapiHostSecretStore off Windows: empty, and a write throws.
        private sealed class ReadOnlyStore : IHostSecretStore
        {
            public string Location => "read-only";

            public bool Contains(string name) => false;

            public Task<string> ReadAsync(string name, CancellationToken ct) => Task.FromResult<string>(null);

            public Task WriteAsync(string name, string value, CancellationToken ct)
                => throw new PlatformNotSupportedException("The host secret store uses DPAPI, which is Windows-only.");

            public Task<bool> CreateAsync(string name, string value, CancellationToken ct)
                => throw new PlatformNotSupportedException("The host secret store uses DPAPI, which is Windows-only.");

            public Task RemoveAsync(string name, CancellationToken ct) => Task.CompletedTask;
        }

        // Both racers read "absent" before either writes, as two first starts would.
        private sealed class RacingStore(IHostSecretStore inner, int racers) : IHostSecretStore
        {
            private readonly TaskCompletionSource _allRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _reads;

            public string Location => inner.Location;

            public bool Contains(string name) => inner.Contains(name);

            public async Task<string> ReadAsync(string name, CancellationToken ct)
            {
                var read = Interlocked.Increment(ref _reads);
                if (read > racers)
                {
                    return await inner.ReadAsync(name, ct);
                }

                if (read == racers)
                {
                    _allRead.SetResult();
                }

                await _allRead.Task.WaitAsync(ct);
                return null;
            }

            public Task WriteAsync(string name, string value, CancellationToken ct) => inner.WriteAsync(name, value, ct);

            public Task<bool> CreateAsync(string name, string value, CancellationToken ct) => inner.CreateAsync(name, value, ct);

            public Task RemoveAsync(string name, CancellationToken ct) => inner.RemoveAsync(name, ct);
        }
    }
}
