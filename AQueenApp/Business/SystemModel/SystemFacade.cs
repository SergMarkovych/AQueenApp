using System.Globalization;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Baseline;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.ModelGateway;
using AQueen.Messages;
using AQueen.Types;
using AQueen.Types.Configurations;
using AQueen.Types.Enums;
using AQueen.Types.Time;
using Microsoft.Extensions.Options;

namespace AQueen.App.Business.SystemModel
{
    // AB#822: projects the model-gateway configuration the DI graph was built from
    // (AddAgentEngine) onto SystemModelMessage. A non-empty fallback chain wins over
    // ModelGateway:Provider exactly as it does at registration; hosts are reduced to
    // host[:port] so a credential embedded in a configured URL never leaves.
    public class SystemFacade(
        IOptions<ModelGatewayOptions> gateway,
        IOptions<GatewayResilienceOptions> resilience,
        IOptions<OllamaSettings> ollama,
        IOptions<LlamaCppSettings> llamaCpp,
        IOptions<ClaudeCliSettings> claudeCli,
        IOptions<ClaudeCliDelegateSettings> claudeCliDelegate,
        IOptions<EscalationSettings> escalation,
        ModelPricingTable pricing,
        IHostStartTime hostStart,
        IOptions<ContractBudgetOptions> budgets,
        IRunIndex runIndex,
        IOptions<FeatureTasksOptions> featureTasks = null) : ISystemFacade
    {
        internal const int TypicalCostWindow = 20;
        internal const int TypicalCostMinimumSample = 5;
        private const string Usd = "USD";

        public Result<RunLimitsMessage> GetLimits()
        {
            var budget = budgets.Value;
            var costs = RecentCosts();
            return Result<RunLimitsMessage>.Ok(new RunLimitsMessage
            {
                CostBudget = new Money(Usd, budget.FormatCostBudgetUsd()),
                Timeout = new Duration(budget.Timeout),
                Modes =
                [
                    ModeLimits(RunMode.Governed, Planner.DefaultMaxSteps, Planner.DefaultTokenBudget, costs),
                    ModeLimits(RunMode.APrime, BaselineContractBuilder.DefaultMaxSteps, BaselineContractBuilder.DefaultTokenBudget, costs),
                ],
                FeatureTasksEnabled = featureTasks?.Value.Enabled == true,
            });
        }

        private static RunModeLimitsMessage ModeLimits(RunMode mode, int maxSteps, int tokenBudget, ILookup<RunMode, decimal> costs)
        {
            var sample = costs[mode].Take(TypicalCostWindow).ToList();
            var typical = sample.Count >= TypicalCostMinimumSample ? Median(sample) : (decimal?)null;
            return new RunModeLimitsMessage
            {
                Mode = mode,
                MaxSteps = maxSteps,
                TokenBudget = tokenBudget,
                TypicalCost = typical is { } cost ? new Money(Usd, cost.ToString("0.00####", CultureInfo.InvariantCulture)) : null,
                TypicalCostSampleSize = typical is null ? 0 : sample.Count,
            };
        }

        // Finished runs, most recent first, that recorded a USD cost in their outcome.
        private ILookup<RunMode, decimal> RecentCosts()
            => runIndex.GetAll()
                .Where(r => r.Outcome?.TotalUsage?.Cost is { Currency: Usd } && r.CompletedAt is not null)
                .OrderByDescending(r => r.CompletedAt)
                .Select(r => (r.Mode, Ok: decimal.TryParse(r.Outcome.TotalUsage.Cost.Amount, NumberStyles.Number, CultureInfo.InvariantCulture, out var usd), Usd: usd))
                .Where(x => x.Ok)
                .ToLookup(x => x.Mode, x => x.Usd);

        private static decimal Median(List<decimal> values)
        {
            values.Sort();
            var mid = values.Count / 2;
            return values.Count % 2 == 1 ? values[mid] : (values[mid - 1] + values[mid]) / 2;
        }

        public Result<SystemModelMessage> GetModel()
        {
            var chain = EffectiveChain();
            var primary = Describe(chain[0]);
            var fallback = chain.Count > 1 ? Describe(chain[1]) : null;
            var delegateModel = ClaudeCliDelegate.EffectiveModel(claudeCliDelegate.Value, escalation.Value);

            return Result<SystemModelMessage>.Ok(new SystemModelMessage
            {
                Provider = primary.Provider,
                ModelId = primary.ModelId,
                Host = primary.Host,
                Location = primary.Location,
                Fallback = fallback is null
                    ? null
                    : new SystemModelFallbackMessage
                    {
                        Provider = fallback.Provider,
                        ModelId = fallback.ModelId,
                        Host = fallback.Host,
                        Location = fallback.Location,
                    },
                Escalation = new SystemModelEscalationMessage
                {
                    Enabled = escalation.Value.Enabled,
                    Provider = ModelProviders.ClaudeCli,
                    ModelId = string.IsNullOrWhiteSpace(delegateModel) ? null : delegateModel,
                },
                HostStartedAt = hostStart.StartedAt,
            });
        }

        // Mirrors AddFallbackGateway: trimmed, case-insensitively de-duplicated chain
        // names in order. AddKeyedProviderGateway rejects unknown names at startup, so
        // every entry here is a known provider. Empty => the single provider.
        private List<string> EffectiveChain()
        {
            var chain = new List<string>();
            foreach (var raw in resilience.Value.FallbackChain ?? [])
            {
                var name = raw?.Trim();
                if (string.IsNullOrEmpty(name))
                {
                    continue;
                }

                var canonical = ModelProviders.Canonical(name);
                if (!chain.Contains(canonical, StringComparer.Ordinal))
                {
                    chain.Add(canonical);
                }
            }

            if (chain.Count == 0)
            {
                chain.Add(ModelProviders.Canonical(gateway.Value.Provider));
            }

            return chain;
        }

        private ProviderView Describe(string provider)
        {
            var (modelId, host) = provider switch
            {
                ModelProviders.Ollama => (ollama.Value.Model, ModelProviders.HostOf(ollama.Value.BaseUrl)),
                ModelProviders.LlamaCpp => (llamaCpp.Value.ModelLabel, ModelProviders.HostOf(llamaCpp.Value.BaseUrl)),
                ModelProviders.ClaudeCli => (claudeCli.Value.Model, null),
                _ => (pricing.Resolve(Planner.DefaultModelProfileRef).ModelId, ModelProviders.AnthropicHost),
            };

            return new ProviderView(provider, modelId, host, LocationOf(provider, host));
        }

        private static ModelLocation LocationOf(string provider, string host)
        {
            if (ModelProviders.IsCloud(provider))
            {
                return ModelLocation.Cloud;
            }

            return host is null || ModelProviders.IsLoopback(host) ? ModelLocation.Local : ModelLocation.Remote;
        }

        private sealed record ProviderView(string Provider, string ModelId, string Host, ModelLocation Location);
    }
}
