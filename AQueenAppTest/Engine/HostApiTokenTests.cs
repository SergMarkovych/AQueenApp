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

            public Task RemoveAsync(string name, CancellationToken ct) => Task.CompletedTask;
        }
    }
}
