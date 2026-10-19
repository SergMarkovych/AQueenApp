using System.Globalization;
using System.Reflection;
using System.Text.Json.Serialization;
using AQueen.Messages;
using AQueen.Types;
using AQueen.Types.Acceptance;
using AQueen.Types.Contracts;
using AQueen.Types.Gateway;

namespace AQueen.App.Business.Run
{
    // AB#813: projects the on-disk run artifacts onto the run-detail API messages.
    internal static class RunDetailProjection
    {
        // Every model gateway prices in USD (ModelPricingTable, the CLI/local
        // gateways); ProviderBudgetLedger treats any other currency as a bug.
        private const string Usd = "USD";

        // Derived from CheckSpec's own polymorphism attributes so the API reports the
        // exact discriminator contract.json carries, and a new check kind needs no edit here.
        private static readonly Dictionary<Type, string> CheckKinds = typeof(CheckSpec)
            .GetCustomAttributes<JsonDerivedTypeAttribute>()
            .ToDictionary(a => a.DerivedType, a => Convert.ToString(a.TypeDiscriminator, CultureInfo.InvariantCulture));

        public static RunContractMessage ToContractMessage(ExecutionContract contract) => new()
        {
            Goal = contract.Goal,
            Criteria = contract.SuccessCriteria
                .Select(c => new RunCriterionMessage
                {
                    Id = c.Id,
                    Description = c.Description,
                    Holdout = c.Holdout,
                    CheckKind = CheckKinds[c.Check.GetType()],
                })
                .ToList(),
            MaxSteps = contract.MaxSteps,
            Timeout = contract.Timeout,
            TokenBudget = contract.TokenBudget,
            CostBudget = contract.CostBudget,
        };

        public static RunAcceptanceMessage ToAcceptanceMessage(AcceptanceDecision decision) => new()
        {
            Verdict = decision.Verdict,
            NextAction = decision.NextAction,
            GateL1 = new RunGateL1Message
            {
                Status = decision.GateL1.Status,
                CriteriaTotal = decision.GateL1.CriteriaTotal,
                CriteriaPassed = decision.GateL1.CriteriaPassed,
                Failures = (decision.GateL1.Failures ?? [])
                    .Select(f => new RunGateL1FailureMessage { CriterionId = f.CriterionId, Message = f.Message })
                    .ToList(),
            },
            GateL2 = decision.GateL2 is { } l2
                ? new RunGateL2Message
                {
                    Status = l2.Status,
                    Score = l2.Score,
                    Threshold = l2.Threshold,
                    HoldoutApplied = l2.HoldoutApplied,
                    Judges = (l2.Judges ?? [])
                        .Select(j => new RunJudgeScoreMessage { JudgeId = j.JudgeId, Score = j.Score })
                        .ToList(),
                }
                : null,
        };

        public static RunDiffMessage ToDiffMessage(DiffSnapshot snapshot) => new()
        {
            Truncated = snapshot.Truncated,
            Entries = snapshot.Entries
                .Select(e => new RunDiffEntryMessage
                {
                    Path = e.Path,
                    Status = ToEntryStatus(e.Status),
                    BeforeContent = e.BeforeContent,
                    AfterContent = e.AfterContent,
                })
                .ToList(),
        };

        // One entry per CallerActorId, ordered by the actor's first call (ties by
        // id, so the order is deterministic), plus run-wide totals. Costs are summed
        // as decimal from Money's decimal-string amounts — never through double.
        public static RunAgentsMessage ToAgentsMessage(IReadOnlyList<ModelCallAuditRow> calls)
        {
            var byActor = new Dictionary<string, AgentAccumulator>(StringComparer.Ordinal);
            var totals = new AgentAccumulator();
            foreach (var call in calls)
            {
                var cost = ParseUsd(call);
                if (!byActor.TryGetValue(call.CallerActorId, out var actor))
                {
                    actor = new AgentAccumulator();
                    byActor.Add(call.CallerActorId, actor);
                }

                actor.Add(call, cost);
                totals.Add(call, cost);
            }

            return new RunAgentsMessage
            {
                Agents = byActor
                    .OrderBy(kv => kv.Value.FirstCallAt)
                    .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                    .Select(kv => new RunAgentActivityMessage
                    {
                        ActorId = kv.Key,
                        Calls = kv.Value.Calls,
                        InputTokens = kv.Value.InputTokens,
                        OutputTokens = kv.Value.OutputTokens,
                        CacheReadTokens = kv.Value.CacheReadTokens,
                        CacheCreationTokens = kv.Value.CacheCreationTokens,
                        Cost = kv.Value.Cost,
                        TotalDurationMs = kv.Value.TotalDurationMs,
                        FirstCallAt = kv.Value.FirstCallAt,
                        LastCallAt = kv.Value.LastCallAt,
                        LastStepNumber = kv.Value.LastStepNumber,
                    })
                    .ToList(),
                Totals = new RunAgentTotalsMessage
                {
                    Calls = totals.Calls,
                    InputTokens = totals.InputTokens,
                    OutputTokens = totals.OutputTokens,
                    CacheReadTokens = totals.CacheReadTokens,
                    CacheCreationTokens = totals.CacheCreationTokens,
                    Cost = totals.Cost,
                    TotalDurationMs = totals.TotalDurationMs,
                },
            };
        }

        private static RunDiffEntryStatus ToEntryStatus(DiffStatus status) => status switch
        {
            DiffStatus.Added => RunDiffEntryStatus.Added,
            DiffStatus.Modified => RunDiffEntryStatus.Modified,
            DiffStatus.Deleted => RunDiffEntryStatus.Deleted,
            _ => throw new InvalidDataException($"diff.json carries an unknown entry status: {status}."),
        };

        // A non-USD or unparseable amount is a recording bug: fail loud rather than
        // serve a total that silently mixes currencies or drops the call.
        private static decimal ParseUsd(ModelCallAuditRow call)
        {
            if (!string.Equals(call.Cost.Currency, Usd, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"model call {call.CallId.Value} is priced in '{call.Cost.Currency}'; run cost rollups are USD-only.");
            }

            return decimal.Parse(call.Cost.Amount, NumberStyles.Number, CultureInfo.InvariantCulture);
        }

        private sealed class AgentAccumulator
        {
            private decimal _costUsd;

            public int Calls { get; private set; }

            public long InputTokens { get; private set; }

            public long OutputTokens { get; private set; }

            public long CacheReadTokens { get; private set; }

            public long CacheCreationTokens { get; private set; }

            public long TotalDurationMs { get; private set; }

            public DateTimeOffset FirstCallAt { get; private set; } = DateTimeOffset.MaxValue;

            public DateTimeOffset LastCallAt { get; private set; } = DateTimeOffset.MinValue;

            public int LastStepNumber { get; private set; }

            // Six decimals like every gateway's amounts ("0.000000"), but never rounded:
            // a sum carrying more precision keeps it.
            public Money Cost => new(Usd, _costUsd.ToString("0.000000############################", CultureInfo.InvariantCulture));

            public void Add(ModelCallAuditRow call, decimal costUsd)
            {
                Calls++;
                InputTokens += call.InputTokens;
                OutputTokens += call.OutputTokens;
                CacheReadTokens += call.CacheReadTokens;
                CacheCreationTokens += call.CacheCreationTokens;
                TotalDurationMs += call.DurationMs;
                _costUsd += costUsd;
                if (call.StartedAt < FirstCallAt)
                {
                    FirstCallAt = call.StartedAt;
                }

                if (call.FinishedAt > LastCallAt)
                {
                    LastCallAt = call.FinishedAt;
                }

                LastStepNumber = Math.Max(LastStepNumber, call.StepNumber);
            }
        }
    }
}
