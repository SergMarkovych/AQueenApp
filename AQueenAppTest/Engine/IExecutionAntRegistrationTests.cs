using System.Collections.Generic;
using AQueen.App.BackgroundTasks;
using AQueen.App.DependencyInjection;
using AQueen.App.Engine.Ants;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Repair;
using AQueen.Tests.TestBase;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // Regression guard (AB#226 fallout): IExecutionAnt must resolve through the
    // real DI container under ValidateOnBuild. IdeAnt exposes several public
    // constructors (production + test seams); registering it by type
    // (AddScoped<IExecutionAnt, IdeAnt>()) made the container's constructor
    // selection ambiguous and threw "Unable to activate type 'IdeAnt'. The
    // following constructors are ambiguous" — but ONLY at app startup, because
    // Program.cs builds the provider with ValidateOnBuild = true. The 238
    // existing tests all construct IdeAnt via `new IdeAnt(...)` directly, so
    // none of them walked the container and none caught it. The fix is the
    // explicit factory registration in EngineExtensions.AddAgentEngine. This
    // test reproduces the startup path: it composes the engine subgraph with
    // the SAME extension methods Startup uses and builds the provider with the
    // SAME ServiceProviderOptions Program.cs uses, so a revert to the
    // by-type registration fails here instead of only at deploy time.
    [TestClass]
    public class IExecutionAntRegistrationTests
    {
        [TestMethod]
        public void ExecutionAnt_ResolvesAsIdeAnt_ThroughContainerWithValidateOnBuild()
        {
            var configuration = BuildEngineConfiguration();

            var services = new ServiceCollection();
            services.AddSingleton(configuration);
            services.AddLogging();

            // The exact engine-subgraph composition Startup performs (Startup.cs).
            // AddConfigurations binds IOptions<ApprovalOptions>; AddApplicationServices
            // registers the singleton TimeProvider — load-bearing here: with
            // TimeProvider resolvable, the by-type registration cannot choose
            // between IdeAnt's 4-arg (.., TimeProvider) and 5-arg (production)
            // constructors and throws the ambiguity error. AddExternalHelpers
            // registers ICommsClient (consumed by CommsApprovalGate);
            // AddAgentEngine registers IExecutionAnt + IModelGateway +
            // IActionDispatcher + RunStore + IApprovalGate.
            services.AddConfigurations(configuration);
            services.AddApplicationServices();
            services.AddExternalHelpers(configuration);
            services.AddAgentEngine(configuration);

            // AB#449: IdeAnt's production ctor now depends on IRunInputAwaiter (the
            // AB#438 pause/resume seam) + IOptions<InboxConsumerOptions> for the
            // answer timeout. AddConfigurations already binds InboxConsumerOptions;
            // register just the awaiter here (the same registration
            // AddRunInfrastructure performs) rather than the whole run-infrastructure
            // subgraph, which would drag in the EF-backed run index this minimal
            // engine-only container doesn't compose.
            services.AddSingleton<IRunInputAwaiter, RunInputAwaiter>();

            // AB#453: RunInputAwaiter now also depends on IRunTopicMap (per-run topic
            // correlation for tier-1 answer routing). Register it here too — the same
            // singleton AddRunInfrastructure adds — so this minimal engine-only graph
            // still validates.
            services.AddSingleton<IRunTopicMap, RunTopicMap>();

            // AB#729: RunInputAwaiter and CommsApprovalGate now also depend on
            // IRunChannelMap (per-run channel correlation for outbound routing). Register
            // it here too — the same singleton AddRunInfrastructure adds — so this minimal
            // engine-only graph still validates under ValidateOnBuild.
            services.AddSingleton<IRunChannelMap, RunChannelMap>();

            // ADR-0023: the Queen reads the project-default risk hint. AddRunInfrastructure
            // registers the project-backed source; this engine-only graph has no project store.
            services.AddSingleton<IRunRiskHintSource>(FixedRiskHint.None);

            // ADR-0025: IdeAnt's prompt resolver reads the run's task kind. AddRunInfrastructure
            // registers the run-index-backed source; there is no index here.
            services.AddSingleton<IRunTaskKindSource>(FixedTaskKind.FixBug);

            // ADR-0022 Phase 4: the Queen's live compiler sends the governance_weakening review
            // notice. Register it here too — the same singleton AddRunInfrastructure adds.
            services.AddSingleton<ICompilerRefusalNotifier, CommsCompilerRefusalNotifier>();

            // AB#839: the Queen and the auditor record the run list's acceptance summary.
            // AddRunInfrastructure registers the run-index-backed recorder; there is no index here.
            services.AddSingleton<IRunAcceptanceRecorder>(new RecordingAcceptanceRecorder());

            // ValidateOnBuild walks every registration — this is the exact point
            // the ambiguous-constructor error throws if IExecutionAnt is reverted
            // to AddScoped<IExecutionAnt, IdeAnt>(). ValidateScopes mirrors the
            // dev-time setting in Program.cs.
            using var provider = services.BuildServiceProvider(new ServiceProviderOptions
            {
                ValidateOnBuild = true,
                ValidateScopes = true,
            });

            using var scope = provider.CreateScope();
            var ant = scope.ServiceProvider.GetRequiredService<IExecutionAnt>();

            Assert.IsInstanceOfType<IdeAnt>(ant);

            // ADR-0023 D5: the scoped Light-lane auditor the hosted audit drain resolves per audit.
            Assert.IsInstanceOfType<LightLaneAuditor>(scope.ServiceProvider.GetRequiredService<ILightLaneAuditor>());
        }

        // Minimum config the engine subgraph needs to resolve IExecutionAnt:
        //  - ModelGateway:Provider "anthropic" selects AnthropicModelGateway,
        //    which builds no HttpClient at registration and makes no network call.
        //  - CommsClient:BaseAddress must be a valid absolute URI: AddCommsClient
        //    sets HttpClient.BaseAddress = new Uri(BaseAddress) when ICommsClient
        //    is constructed (an empty value would throw UriFormatException). No
        //    live endpoint is contacted at registration/resolution time.
        //  - Approval section is bound to ApprovalOptions; left default-OFF.
        private static IConfiguration BuildEngineConfiguration()
        {
            return new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["ModelGateway:Provider"] = "anthropic",
                    ["CommsClient:BaseAddress"] = "http://localhost:9/",
                    ["Approval:ChannelId"] = "test-channel",
                    ["Approval:PolicyName"] = "test-policy",
                })
                .Build();
        }
    }
}
