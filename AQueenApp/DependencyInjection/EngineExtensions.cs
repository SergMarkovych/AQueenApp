using AQueen.App.BackgroundTasks;
using AQueen.App.Business.Run;
using AQueen.App.Engine.Ants;
using AQueen.App.Engine.Baseline;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Repair;
using AQueen.App.Engine.Runtime;
using AQueen.Types.Acceptance;
using AQueen.Types.Configurations;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace AQueen.App.DependencyInjection;

public static partial class ServicesExtensions
{
    // Registers the agent engine: Model Gateway, Action Sandbox, Execution Ants,
    // the Deliberation / Repair roles, and the run-tree persistence store.
    // The model gateway is selected by ModelGateway:Provider configuration
    // ("anthropic" | "ollama" | "llamacpp") — see ADR-0007 and ADR-0008.
    public static void AddAgentEngine(this IServiceCollection services, IConfiguration configuration)
    {
        // Infrastructure shared by every provider.
        services.AddProcessLauncher();
        // ADR-0024 D3: the ledger HMAC key comes from the host-only DPAPI store; the
        // environment variable is a fallback, refused under RunCodeIsolationAttested. The
        // guard is registered before every hosted service that reads the key, so a refused
        // key source stops startup first.
        services.AddSingleton<IHostSecretStore>(_ => new DpapiHostSecretStore(DpapiHostSecretStore.DefaultDirectory));
        services.AddSingleton<ISecretProvider, HostSecretProvider>();
        services.AddSingleton<IUserEnvironmentVariables, UserEnvironmentVariables>();
        services.AddHostedService<LedgerKeySourceStartupGuard>();
        services.AddSingleton<ModelPricingTable>();

        // AB#754: the ledger hash-chain signer. Keyed by a secret resolved lazily via
        // ISecretProvider at first write, so building the DI graph never needs the key;
        // a run that appends to the ledger fails loud (fail-closed) if it is unset.
        services.AddSingleton<ILedgerChainSigner, HmacLedgerChainSigner>();

        // AB#832: outcome.json is signed with the same key, through the ledger signer.
        services.AddSingleton<IOutcomeSigner, HmacOutcomeSigner>();

        // AB#849: and so is every journal.jsonl line, chained and verified on read.
        services.AddSingleton<IJournalSigner, HmacJournalSigner>();

        // AB#820: the one runs root, resolved once to its real path. Every writer of run records
        // below gets it, and the working-dir policy refuses a run folder that overlaps it. A
        // plain value, so registered as itself.
        services.AddSingleton(sp => RunsRootPath.Resolve(sp.GetRequiredService<IOptions<RunsRootOptions>>().Value));

        // AB#754: RunStore is chained in production (signer injected); AB#753: the
        // content-addressed blob store shares the same runs/ tree.
        services.AddSingleton(sp => new RunStore(
            sp.GetRequiredService<RunsRootPath>().Real,
            sp.GetRequiredService<ILedgerChainSigner>(),
            sp.GetRequiredService<IOutcomeSigner>(),
            sp.GetRequiredService<IJournalSigner>()));

        // AB#915 (ADR-0025 AD-2): the signed preview record, under the same runs root and signed with
        // the same ledger key as the run it may become.
        services.AddSingleton<IPreviewRecordStore>(sp => new PreviewRecordStore(
            sp.GetRequiredService<RunsRootPath>().Real,
            sp.GetRequiredService<ILedgerChainSigner>(),
            sp.GetRequiredService<IOptions<PreviewRecordOptions>>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<PreviewRecordStore>>()));

        services.AddSingleton<IContentStore>(sp => new FileContentStore(sp.GetRequiredService<RunsRootPath>().Real));
        services.AddSingleton<IModelCallAuditor>(sp => new JsonlAuditor(sp.GetRequiredService<RunsRootPath>().Real));
        services.AddSingleton<IDiffSnapshotter, LedgerDiffSnapshotter>();

        // AB#812: per-run stage progress (progress.json). Scoped like Queen and
        // BaselineRunner so the orchestrator and the dispatcher share one instance —
        // and one in-memory phase history — per run scope.
        services.AddScoped<IRunPhaseRecorder, RunPhaseRecorder>();

        // AB#562: durable single-writer memory layer. Standalone this PR — not yet
        // wired into the run loop. MemoryStore is the append-only sink; MemoryWriter
        // is the only write path and owns conflict surfacing.
        services.AddSingleton<IMemoryStore>(_ => new MemoryStore("memory"));
        services.AddSingleton<IMemoryWriter>(sp => new MemoryWriter(
            sp.GetRequiredService<IMemoryStore>(),
            sp.GetRequiredService<TimeProvider>()));

        // AB#746: the governed cross-run READ half. Deterministic; default-OFF via
        // RecallOptions (returns null until Recall:Enabled).
        services.AddSingleton<IMemoryRecall, MemoryRecall>();

        // AB#747: re-resolves a recalled claim's SourceRunId label against the run
        // store's ground truth (don't trust the label). Deterministic. The resolver
        // depends on the narrow IRunOutcomeProbe seam (delegates to RunStore)
        // so its per-claim fail-closed guarantee is testable.
        services.AddSingleton<IRunOutcomeProbe, RunStoreOutcomeProbe>();
        services.AddSingleton<IMemoryProvenanceResolver, MemoryProvenanceResolver>();

        // Body capture (debug-only). NullModelBodyCapturer is a no-op;
        // JsonlModelBodyCapturer writes raw bodies to model-bodies.jsonl.
        // Selected via ModelGateway:CaptureBodies.
        var captureBodies = string.Equals(
            configuration["ModelGateway:CaptureBodies"], "true",
            StringComparison.OrdinalIgnoreCase);
        if (captureBodies)
        {
            services.AddSingleton<IModelBodyCapturer>(sp => new JsonlModelBodyCapturer(sp.GetRequiredService<RunsRootPath>().Real));
        }
        else
        {
            services.AddSingleton<IModelBodyCapturer, NullModelBodyCapturer>();
        }

        // Model gateway selection.
        // AB#755: when a resilience fallback chain is configured, IModelGateway is
        // the FallbackGateway composite over the named per-provider gateways. With
        // an empty chain the legacy single-provider selection below is used
        // unchanged, so the no-chain path is byte-for-byte the prior behavior.
        var resilience = new GatewayResilienceOptions();
        configuration.GetSection(GatewayResilienceOptions.SectionName).Bind(resilience);
        services.Configure<GatewayResilienceOptions>(
            configuration.GetSection(GatewayResilienceOptions.SectionName));

        if (resilience.FallbackChain is { Length: > 0 })
        {
            AddFallbackGateway(services, configuration, resilience.FallbackChain);
        }
        else
        {
            var provider = configuration["ModelGateway:Provider"]?.Trim() ?? "anthropic";
            if (string.Equals(provider, "ollama", StringComparison.OrdinalIgnoreCase))
            {
                var baseUrl = configuration["OllamaSettings:BaseUrl"] ?? "http://localhost:11434";
                services.AddHttpClient(OllamaModelGateway.HttpClientName, client =>
                {
                    client.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
                    // Local models can take a long time on CPU / small GPUs; the
                    // retry policy still gives up after MaxAttempts.
                    client.Timeout = TimeSpan.FromMinutes(5);
                });
                services.AddSingleton<IModelGateway, OllamaModelGateway>();
            }
            else if (string.Equals(provider, "llamacpp", StringComparison.OrdinalIgnoreCase))
            {
                var baseUrl = configuration["LlamaCppSettings:BaseUrl"] ?? "http://localhost:8080";
                services.AddHttpClient(LlamaCppModelGateway.HttpClientName, client =>
                {
                    client.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
                    client.Timeout = TimeSpan.FromMinutes(5);
                });
                services.AddSingleton<IModelGateway, LlamaCppModelGateway>();
            }
            else if (string.Equals(provider, "claude-cli", StringComparison.OrdinalIgnoreCase))
            {
                // Local Claude Code CLI under subscription auth (no API key).
                // The runner shells claude.exe; settings bind from ClaudeCliSettings.
                services.AddSingleton<IClaudeCliRunner, ClaudeCliRunner>();
                services.AddSingleton<IModelGateway, ClaudeCliModelGateway>();
            }
            else
            {
                services.AddSingleton<IModelGateway, AnthropicModelGateway>();
            }
        }

        // Claude CLI delegate (AB#545): runs the local claude CLI as a FULL agent to
        // perform a bounded sub-task inside a run's sandbox dir, contained by cwd +
        // no --add-dir, with a protected-path escape backstop. Distinct from the
        // claude-cli MODEL provider above (ADR-0013), which walls the CLI at one turn.
        // IdeAnt calls it as the last-resort escalation (AB#546, below); each run it makes is
        // written to the model-call audit (AB#823).
        services.AddScoped<IClaudeCliProcess, ClaudeCliProcess>();
        services.AddScoped<IClaudeCliDelegate, ClaudeCliDelegate>();

        // Action Sandbox.
        services.AddScoped<IActionHandler, ListFilesHandler>();
        services.AddScoped<IActionHandler, ReadFileHandler>();
        services.AddScoped<IActionHandler, EditFileHandler>();
        services.AddScoped<IActionHandler, ReplaceInFileHandler>();
        services.AddScoped<IActionHandler, CreateFileHandler>();
        services.AddScoped<IActionHandler, RunTestsHandler>();
        services.AddScoped<IActionDispatcher, ActionDispatcher>();

        // AB#529 saga compensation: durable before-image rollback on a failure
        // trigger. Registered through the interface; reuses the RunStore seam.
        services.AddScoped<ICompensator>(sp => new Compensator(sp.GetRequiredService<RunStore>()));

        // Human-in-the-loop approval gate (T7 / AB#226). Registered through the
        // interface; consults Comms via ICommsClient. Config-driven and
        // default-OFF (see ApprovalOptions.RequireApprovalForActionKinds).
        services.AddScoped<IApprovalGate, CommsApprovalGate>();

        // Execution Ant. v1 has one type; routing is hardcoded (the King role,
        // folded into Planner per ADR-0004). Constructed via an explicit factory:
        // IdeAnt exposes several public constructors (production + test seams), which
        // the container cannot disambiguate on its own, so name the deps here.
        // AB#546: the last-resort claude-cli escalation delegate + its settings are
        // passed as optional ctor args. They are inert unless EscalationSettings:Enabled
        // is true, so wiring them here does not change the default pure-spine behavior.
        services.AddScoped<IExecutionAnt>(sp => new IdeAnt(
            sp.GetRequiredService<IModelGateway>(),
            sp.GetRequiredService<IActionDispatcher>(),
            sp.GetRequiredService<RunStore>(),
            sp.GetRequiredService<IApprovalGate>(),
            sp.GetRequiredService<IOptions<ApprovalOptions>>(),
            sp.GetRequiredService<IRunInputAwaiter>(),
            sp.GetRequiredService<IOptions<InboxConsumerOptions>>(),
            sp.GetRequiredService<IClaudeCliDelegate>(),
            sp.GetRequiredService<IOptions<EscalationSettings>>(),
            sp.GetRequiredService<ICompensator>(),
            sp.GetRequiredService<IRunPhaseRecorder>(),
            sp.GetRequiredService<IOptions<ContractBudgetOptions>>(),
            sp.GetRequiredService<IProcessLauncher>(),
            sp.GetRequiredService<IKnownTestsLister>(),
            sp.GetRequiredService<IRunStartBaseline>(),
            sp.GetRequiredService<IAntPromptTemplateResolver>(),
            sp.GetRequiredService<ITestEditPolicy>(),
            sp.GetRequiredService<IFeatureProof>(),
            sp.GetRequiredService<IAssemblyHookCheck>()));

        // ADR-0025 D1 (AB#875): the per-test red-then-green proof of a feature run. Singleton: its
        // dependencies are singletons and its per-run state travels in each request.
        services.AddSingleton<IFeatureProof, FeatureProof>();

        // AB#891: test setup code outside the test roots, read from the built test assemblies of an
        // add-only run. Singleton: stateless over the singleton launcher; per-run facts travel in
        // each run's gate.
        services.AddSingleton<IAssemblyHookCheck, AssemblyHookCheck>();

        // ADR-0025 D3: the IDE Ant's prompt template per task kind. Singleton: stateless over the
        // FeatureTasks options and the singleton task-kind source (AddRunInfrastructure).
        services.AddSingleton<IAntPromptTemplateResolver, AntPromptTemplateResolver>();

        // ADR-0025 D2 (AB#913): proposes the task kind from the goal and the folder's facts. Singleton:
        // pure over the ContractCompiler options. Nothing calls it yet; the preview job (AB#916) will.
        services.AddSingleton<ITaskKindProposer, TaskKindProposer>();

        // ADR-0025 AD-1: add-only tests for an "Add a feature" run with the flag on. Singleton for
        // the same reason; the Planner builds contracts with it and the dispatcher judges writes.
        // The task-kind source is resolved on first use from the root provider (a singleton too).
        services.AddSingleton<ITestEditPolicy>(sp => new RunTestEditPolicy(
            sp.GetRequiredService<IRunTaskKindSource>,
            sp.GetRequiredService<IOptions<FeatureTasksOptions>>()));

        // Deliberation + Repair roles.
        services.AddScoped<Planner>();

        // Intent -> Task Contract compiler (AB#531); reuses Planner.BuildContract for the
        // contract scaffold. ADR-0022: ContractCompiler:Mode is Off by default; Shadow runs it
        // beside Plan in the Queen and records it, never acting on it; Live (Phase 4) makes the
        // compiled contract authoritative for governed runs through IContractCompilerLive.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<ContractCompilerOptions>, ContractCompilerOptionsValidator>());
        services.AddOptions<ContractCompilerOptions>()
            .Bind(configuration.GetSection(ContractCompilerOptions.SectionName))
            .ValidateOnStart();
        services.AddScoped<ContractCompiler>();
        services.AddScoped<IContractCompilerShadow, ContractCompilerShadow>();
        // AB#904: the task-kind source is resolved on first use, as for ITestEditPolicy above.
        services.AddScoped<IContractCompilerLive>(sp => ActivatorUtilities.CreateInstance<ContractCompilerLive>(
            sp, (Func<IRunTaskKindSource>)sp.GetRequiredService<IRunTaskKindSource>));
        services.AddHostedService<LiveCompilerStartupGuard>();
        services.AddSingleton<IKnownTestsLister, DotnetKnownTestsLister>();

        // AB#766 (ADR-0022 Phase 5 precondition): the run-start test baseline. Stateless; the
        // snapshot lives in the run's journal, so the Live compile and IdeAnt in one run scope
        // (or across a resume) read the same capture. Scoped like the run's other roles.
        services.AddScoped<IRunStartBaseline, JournaledRunStartBaseline>();

        // AB#751 / ADR-0015: governance-controlled acceptance policy (L2 threshold,
        // sample rate, ensemble aggregation, version). Bound from configuration; the
        // LLM judge never sees these values. Critic resolves it via IOptions.
        services.Configure<AcceptancePolicy>(
            configuration.GetSection(AcceptancePolicy.SectionName));
        // Budgets are safety caps: a bad value must stop the host at boot, not fail
        // each run later when the Planner is first resolved.
        services.AddOptions<ContractBudgetOptions>()
            .Bind(configuration.GetSection(ContractBudgetOptions.SectionName))
            .Validate(
                options => ContractBudgetOptions.Validate(options) is null,
                $"{ContractBudgetOptions.SectionName}: CostBudgetUsd, TimeoutMinutes and CriterionRunTimeoutMinutes must be positive.")
            .ValidateOnStart();

        services.AddScoped<Critic>();

        // ADR-0023 D5: the post-hoc Light-lane audit. The queue is a singleton shared by the
        // per-run Queen (submit) and the hosted drain (LightLaneAuditService); it keys the
        // sample and signs pending markers with the ledger signer. The auditor is scoped like
        // the Critic it drives, resolved per audit from its own scope.
        services.AddSingleton<ILowRiskCorroboration, NoLowRiskCorroboration>();
        services.AddSingleton<LightLaneAuditQueue>();
        services.AddSingleton<ILightLaneAuditQueue>(sp => sp.GetRequiredService<LightLaneAuditQueue>());
        services.AddScoped<ILightLaneAuditor, LightLaneAuditor>();
        services.AddHostedService<LightLaneAuditService>();
        services.AddScoped<SemanticGrader>();
        services.AddSingleton<IReferenceTestsPolicy, ReferenceTestsPolicy>();
        services.AddScoped<IReferenceTestsRunner, ReferenceTestsRunner>();
        services.AddScoped<IDomainVerificationRunner, DomainVerificationRunner>();
        services.AddScoped<Healer>();
        services.AddScoped<Queen>();

        // AB#554: the "A-prime" ungoverned baseline codepath, additive and separate
        // from Queen/IdeAnt. BaselineAnt is registered as its CONCRETE type (not as
        // IExecutionAnt) so it does NOT collide with or replace the governed
        // IExecutionAnt -> IdeAnt registration above. Invoked explicitly by the
        // benchmark/test, never on the default run path. HTTP routing is a deferred
        // follow-up (shares the seam with AB#527).
        services.AddScoped<BaselineContractBuilder>();
        services.AddScoped<BaselineAnt>();
        services.AddScoped<BaselineRunner>();
    }

    // AB#755: register each named provider as a KEYED IModelGateway and the
    // non-keyed FallbackGateway composite over them, in chain order. Duplicates
    // (case-insensitive) are collapsed so a repeated provider name registers once.
    private static void AddFallbackGateway(
        IServiceCollection services, IConfiguration configuration, string[] fallbackChain)
    {
        var orderedNames = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in fallbackChain)
        {
            var name = raw?.Trim();
            if (string.IsNullOrEmpty(name) || !seen.Add(name))
            {
                continue;
            }
            orderedNames.Add(name);
            AddKeyedProviderGateway(services, configuration, name);
        }

        if (orderedNames.Count == 0)
        {
            throw new InvalidOperationException(
                $"{GatewayResilienceOptions.SectionName}:{nameof(GatewayResilienceOptions.FallbackChain)} " +
                "contained no usable provider names.");
        }

        var chainNames = orderedNames.ToArray();
        services.AddSingleton<IModelGateway>(sp => new FallbackGateway(
            chainNames.Select(name => new GatewayProvider(
                name, sp.GetRequiredKeyedService<IModelGateway>(name))).ToList(),
            sp.GetRequiredService<IOptions<GatewayResilienceOptions>>(),
            sp.GetRequiredService<TimeProvider>()));
    }

    private static void AddKeyedProviderGateway(
        IServiceCollection services, IConfiguration configuration, string name)
    {
        if (string.Equals(name, "ollama", StringComparison.OrdinalIgnoreCase))
        {
            var baseUrl = configuration["OllamaSettings:BaseUrl"] ?? "http://localhost:11434";
            services.AddHttpClient(OllamaModelGateway.HttpClientName, client =>
            {
                client.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
                client.Timeout = TimeSpan.FromMinutes(5);
            });
            services.AddKeyedSingleton<IModelGateway, OllamaModelGateway>(name);
        }
        else if (string.Equals(name, "llamacpp", StringComparison.OrdinalIgnoreCase))
        {
            var baseUrl = configuration["LlamaCppSettings:BaseUrl"] ?? "http://localhost:8080";
            services.AddHttpClient(LlamaCppModelGateway.HttpClientName, client =>
            {
                client.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
                client.Timeout = TimeSpan.FromMinutes(5);
            });
            services.AddKeyedSingleton<IModelGateway, LlamaCppModelGateway>(name);
        }
        else if (string.Equals(name, "claude-cli", StringComparison.OrdinalIgnoreCase))
        {
            services.AddSingleton<IClaudeCliRunner, ClaudeCliRunner>();
            services.AddKeyedSingleton<IModelGateway, ClaudeCliModelGateway>(name);
        }
        else if (string.Equals(name, "anthropic", StringComparison.OrdinalIgnoreCase))
        {
            services.AddKeyedSingleton<IModelGateway, AnthropicModelGateway>(name);
        }
        else
        {
            throw new InvalidOperationException(
                $"Unknown provider '{name}' in " +
                $"{GatewayResilienceOptions.SectionName}:{nameof(GatewayResilienceOptions.FallbackChain)}. " +
                "Valid providers: anthropic, ollama, llamacpp, claude-cli.");
        }
    }
}
