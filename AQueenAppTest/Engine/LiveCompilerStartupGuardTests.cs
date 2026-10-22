using AQueen.App.DependencyInjection;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Persistence;
using AQueen.Types.Configurations;
using AQueen.Types.Enums;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // ADR-0022 Phase 4: Live replays a journaled compile only against a signed ledger, so a host
    // without the ledger HMAC key must not start in Live (every resumed Live run would be refused).
    [TestClass]
    public class LiveCompilerStartupGuardTests
    {
        [TestMethod]
        public async Task Live_WithoutTheLedgerKey_StopsStartup_NamingTheKey()
        {
            // Retrieve
            var guard = Guard(ContractCompilerMode.Live, new Secrets(null));

            // Capture
            var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => guard.StartAsync(CancellationToken.None)).ConfigureAwait(false);

            // Assert
            StringAssert.Contains(thrown.Message, "ContractCompiler:Mode=Live");
            StringAssert.Contains(thrown.Message, HmacLedgerChainSigner.KeyName);
        }

        [TestMethod]
        public async Task Live_WithTheLedgerKey_Starts()
        {
            // Retrieve
            var secrets = new Secrets("a-key");
            var guard = Guard(ContractCompilerMode.Live, secrets);

            // Capture
            await guard.StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(HmacLedgerChainSigner.KeyName, secrets.Asked.Single());
        }

        [TestMethod]
        [DataRow(ContractCompilerMode.Off)]
        [DataRow(ContractCompilerMode.Shadow)]
        public async Task OffAndShadow_NeverNeedTheKeyAtStartup(ContractCompilerMode mode)
        {
            // Retrieve
            var secrets = new Secrets(null);
            var guard = Guard(mode, secrets);

            // Capture
            await guard.StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, secrets.Asked.Count);
        }

        [TestMethod]
        public void AddAgentEngine_RegistersTheGuardAsAHostedService()
        {
            // Retrieve
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["ModelGateway:Provider"] = "anthropic" }).Build();
            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(configuration);
            services.AddLogging();
            services.AddConfigurations(configuration);
            services.AddApplicationServices();

            // Capture
            services.AddAgentEngine(configuration);

            // Assert
            Assert.IsTrue(services.Any(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(LiveCompilerStartupGuard)));
        }

        private static LiveCompilerStartupGuard Guard(ContractCompilerMode mode, ISecretProvider secrets)
            => new(Options.Create(new ContractCompilerOptions { Mode = mode }), secrets);

        private sealed class Secrets(string value) : ISecretProvider
        {
            public List<string> Asked { get; } = [];

            public Task<string> GetSecretAsync(string name, CancellationToken ct)
            {
                Asked.Add(name);
                return value is null
                    ? Task.FromException<string>(new InvalidOperationException($"Required secret '{name}' is missing or empty."))
                    : Task.FromResult(value);
            }
        }
    }
}
