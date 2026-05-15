using AQueen.App.Engine.ModelGateway;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    [TestClass]
    public class EnvVarSecretProviderTests
    {
        // Long random-suffixed name so we never collide with a real env var.
        private const string TestEnvVar = "AQUEEN_TEST_SECRET_E2B6A4F1";

        private readonly EnvVarSecretProvider _sut = new();

        [TestMethod]
        public async Task GetSecretAsync_ReturnsValueFromEnvVar()
        {
            Environment.SetEnvironmentVariable(TestEnvVar, "the-secret");
            try
            {
                var value = await _sut.GetSecretAsync(TestEnvVar, CancellationToken.None).ConfigureAwait(false);
                Assert.AreEqual("the-secret", value);
            }
            finally
            {
                Environment.SetEnvironmentVariable(TestEnvVar, null);
            }
        }

        [TestMethod]
        public async Task GetSecretAsync_Throws_WhenEnvVarMissing()
        {
            Environment.SetEnvironmentVariable(TestEnvVar, null);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => _sut.GetSecretAsync(TestEnvVar, CancellationToken.None)).ConfigureAwait(false);
        }

        [TestMethod]
        public async Task GetSecretAsync_Throws_WhenEnvVarEmpty()
        {
            Environment.SetEnvironmentVariable(TestEnvVar, string.Empty);
            try
            {
                await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                    () => _sut.GetSecretAsync(TestEnvVar, CancellationToken.None)).ConfigureAwait(false);
            }
            finally
            {
                Environment.SetEnvironmentVariable(TestEnvVar, null);
            }
        }

        [TestMethod]
        [DataRow(null)]
        [DataRow("")]
        public async Task GetSecretAsync_Throws_OnInvalidSecretName(string name)
        {
            // null -> ArgumentNullException, "" -> ArgumentException; both derive
            // from ArgumentException, which MSTest's ThrowsAsync accepts.
            await Assert.ThrowsAsync<ArgumentException>(
                () => _sut.GetSecretAsync(name, CancellationToken.None)).ConfigureAwait(false);
        }

        [TestMethod]
        public async Task GetSecretAsync_RespectsCancellation()
        {
            using var cts = new CancellationTokenSource();
            await cts.CancelAsync().ConfigureAwait(false);

            await Assert.ThrowsExactlyAsync<OperationCanceledException>(
                () => _sut.GetSecretAsync(TestEnvVar, cts.Token)).ConfigureAwait(false);
        }
    }
}
