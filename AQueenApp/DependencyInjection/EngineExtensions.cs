using AQueen.App.BackgroundTasks;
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
        services.AddSingleton<ISecretProvider, EnvVarSecretProvider>();
        services.AddSingleton<ModelPricingTable>();

        // AB#754: the ledger hash-chain signer. Keyed by a secret resolved lazily via
        // ISecretProvider at first write, so building the DI graph never needs the key;
        // a run that appends to the ledger fails loud (fail-closed) if it is unset.
        services.AddSingleton<ILedgerChainSigner, HmacLedgerChainSigner>();

        // AB#754: RunStore is chained in production (signer injected); AB#753: the
        // content-addressed blob store shares the same runs/ tree.
        services.AddSingleton(sp => new RunStore("runs", sp.GetRequiredService<ILedgerChainSigner>()));
        services.AddSingleton<IContentStore>(_ => new FileContentStore("runs"));
        services.AddSingleton<IModelCallAuditor>(_ => new JsonlAuditor("runs"));
        services.AddSingleton<IDiffSnapshotter, LedgerDiffSnapshotter>();

        // AB#562: durable single-writer memory layer. Standalone this PR — not yet
        // wired into the run loop. MemoryStore is the append-only sink; MemoryWriter
        // is the only write path and owns conflict surfacing.
        services.AddSingleton<IMemoryStore>(_ => new MemoryStore("memory"));
        services.AddSingleton<IMemoryWriter>(sp => new MemoryWriter(
            sp.GetRequiredService<IMemoryStore>(),
            sp.GetRequiredService<TimeProvider>()));

        // Body capture (debug-only). NullModelBodyCapturer is a no-op;
        // JsonlModelBodyCapturer writes raw bodies to model-bodies.jsonl.
        // Selected via ModelGateway:CaptureBodies.
        var captureBodies = string.Equals(
            configuration["ModelGateway:CaptureBodies"], "true",
            StringComparison.OrdinalIgnoreCase);
        if (captureBodies)
        {
            services.AddSingleton<IModelBodyCapturer>(_ => new JsonlModelBodyCapturer("runs"));
        }
        else
        {
            services.AddSingleton<IModelBodyCapturer, NullModelBodyCapturer>();
        }

        // Model gateway selection.
        var provider = configuration["ModelGateway:Provider"] ?? "anthropic";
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

        // Claude CLI delegate (AB#545): runs the local claude CLI as a FULL agent to
        // perform a bounded sub-task inside a run's sandbox dir, contained by cwd +
        // no --add-dir, with a protected-path escape backstop. Distinct from the
        // claude-cli MODEL provider above (ADR-0013), which walls the CLI at one turn.
        // Runner-only here: not yet wired into the IdeAnt loop (AB#546) or metrics (AB#547).
        services.AddScoped<IClaudeCliProcess, ClaudeCliProcess>();
        services.AddScoped<IClaudeCliDelegate, ClaudeCliDelegate>();

        // Action Sandbox.
        services.AddScoped<IActionHandler, ListFilesHandler>();
        services.AddScoped<IActionHandler, ReadFileHandler>();
        services.AddScoped<IActionHandler, EditFileHandler>();
        services.AddScoped<IActionHandler, ReplaceInFileHandler>();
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
            sp.GetRequiredService<ICompensator>()));

        // Deliberation + Repair roles.
        services.AddScoped<Planner>();

        // Intent -> Task Contract compiler (AB#531). Standalone service; reuses
        // Planner.BuildContract for the contract scaffold. Not wired into the run loop.
        services.Configure<ContractCompilerOptions>(
            configuration.GetSection(ContractCompilerOptions.SectionName));
        services.AddScoped<ContractCompiler>();

        // AB#751 / ADR-0015: governance-controlled acceptance policy (L2 threshold,
        // sample rate, ensemble aggregation, version). Bound from configuration; the
        // LLM judge never sees these values. Critic resolves it via IOptions.
        services.Configure<AcceptancePolicy>(
            configuration.GetSection(AcceptancePolicy.SectionName));

        services.AddScoped<Critic>();
        services.AddScoped<SemanticGrader>();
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
}
