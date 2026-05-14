using AQueen.App.Engine.Ants;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Repair;
using AQueen.App.Engine.Runtime;

namespace AQueen.App.DependencyInjection;

public static partial class ServicesExtensions
{
    // Registers the agent engine: Model Gateway, Action Sandbox, Execution Ants,
    // the Deliberation / Repair roles, and the run-tree persistence store.
    // Consumed by the RunFacade (HTTP layer) — see Phase D.
    public static void AddAgentEngine(this IServiceCollection services)
    {
        // Infrastructure — stateless, singletons.
        services.AddSingleton<ISecretProvider, EnvVarSecretProvider>();
        services.AddSingleton<ModelPricingTable>();

        // On-disk run tree + model-call audit. The runs root is a fixed relative
        // folder at v1; Phase E makes it configurable alongside the EF run index.
        services.AddSingleton(_ => new RunStore("runs"));
        services.AddSingleton<IModelCallAuditor>(_ => new JsonlAuditor("runs"));

        services.AddSingleton<IModelGateway, AnthropicModelGateway>();

        // Action Sandbox — handlers + dispatcher.
        services.AddScoped<IActionHandler, ReadFileHandler>();
        services.AddScoped<IActionHandler, EditFileHandler>();
        services.AddScoped<IActionHandler, RunTestsHandler>();
        services.AddScoped<IActionDispatcher, ActionDispatcher>();

        // Execution Ant. v1 has one type; routing is hardcoded in the Queen
        // (the King role, folded into Planner per ADR-0004).
        services.AddScoped<IExecutionAnt, IdeAnt>();

        // Deliberation + Repair roles.
        services.AddScoped<Planner>();
        services.AddScoped<Critic>();
        services.AddScoped<Healer>();
        services.AddScoped<Queen>();
    }
}
