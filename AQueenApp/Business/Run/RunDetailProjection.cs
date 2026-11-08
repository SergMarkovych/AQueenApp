using System.Globalization;
using System.Reflection;
using System.Text.Json.Serialization;
using AQueen.App.Engine.Deliberation;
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

        // AB#859: a prose-only criterion carries no machine check; the reviewer judges it.
        private const string JudgedCheckKind = "judged";

        public static RunContractMessage ToContractMessage(ExecutionContract contract) => new()
        {
            Goal = contract.Goal,
            Criteria = contract.SuccessCriteria
                .Select(c => new RunCriterionMessage
                {
                    Id = c.Id,
                    Description = c.Description,
                    Holdout = c.Holdout,
                    CheckKind = c switch
                    {
                        { Check: { } check } => CheckKinds[check.GetType()],
                        { ProseOnly: true } => JudgedCheckKind,
                        _ => null,
                    },
                })
                .ToList(),
            MaxSteps = contract.MaxSteps,
            Timeout = contract.Timeout,
            TokenBudget = contract.TokenBudget,
            CostBudget = contract.CostBudget,
        };

        // AB#905: a refused compile's drafted checks. A kind outside the CheckSpec catalogue is
        // not reported; the budgets stay unset since nothing was sealed.
        public static RunContractMessage ToRefusedContractMessage(string goal, IReadOnlyList<RefusedDraftCriterion> drafted) => new()
        {
            Goal = goal,
            Criteria = drafted
                .Select(c => new RunCriterionMessage
                {
                    Id = c.Id,
                    Description = c.Description,
                    CheckKind = c.CheckKind is not null && CheckKinds.ContainsValue(c.CheckKind) ? c.CheckKind : null,
                    Command = c.Command,
                })
                .ToList(),
            Refused = true,
        };

        public static RunAcceptanceMessage ToAcceptanceMessage(AcceptanceDecision decision) => new()
        {
            Verdict = decision.Verdict,
            NextAction = decision.NextAction,
            EvidencePresent = decision.FalseCompletionGuard.EvidencePresent,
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
                    Criteria = l2.Criteria?
                        .Select(c => new RunJudgedCriterionMessage { CriterionId = c.CriterionId, Score = c.Score, Met = c.Score >= l2.Threshold })
                        .ToList(),
                }
                : null,
        };

        public static RunProgressMessage ToProgressMessage(RunProgress progress) => new()
        {
            RunId = progress.RunId,
            Phase = progress.Phase,
            PhaseStartedAt = progress.PhaseStartedAt,
            History = (progress.History ?? [])
                .Where(m => m is not null)
                .Select(m => new RunPhaseMarkMessage { Phase = m.Phase, StartedAt = m.StartedAt })
                .ToList(),
            OwnerWaitMs = progress.OwnerWaitMs,
            AwaitingAnswerSince = progress.AwaitingAnswerSince,
            AnswerDeadline = progress.AnswerDeadline,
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
        // AB#822: each entry and the totals also break the calls down per model /
        // provider / host; rows written before AB#822 group under a null provider/host.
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
                        Models = kv.Value.Models(),
                        LastModelId = kv.Value.LastCall?.ModelId,
                        LastProvider = kv.Value.LastCall?.Provider,
                        LastHost = kv.Value.LastCall?.Host,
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
                    Models = totals.Models(),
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

        // Six decimals like every gateway's amounts ("0.000000"), but never rounded:
        // a sum carrying more precision keeps it.
        private static Money ToUsd(decimal amount)
            => new(Usd, amount.ToString("0.000000############################", CultureInfo.InvariantCulture));

        private sealed class AgentAccumulator
        {
            private readonly Dictionary<ModelKey, ModelAccumulator> _models = [];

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

            // The call with the latest start; on a tie the later row in the file wins.
            public ModelCallAuditRow LastCall { get; private set; }

            public Money Cost => ToUsd(_costUsd);

            public List<RunAgentModelMessage> Models() => _models
                .OrderByDescending(kv => kv.Value.Calls)
                .ThenBy(kv => kv.Key.ModelId, StringComparer.Ordinal)
                .ThenBy(kv => kv.Key.Provider, StringComparer.Ordinal)
                .ThenBy(kv => kv.Key.Host, StringComparer.Ordinal)
                .Select(kv => new RunAgentModelMessage
                {
                    ModelId = kv.Key.ModelId,
                    Provider = kv.Key.Provider,
                    Host = kv.Key.Host,
                    Calls = kv.Value.Calls,
                    Cost = ToUsd(kv.Value.CostUsd),
                })
                .ToList();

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

                if (LastCall is null || call.StartedAt >= LastCall.StartedAt)
                {
                    LastCall = call;
                }

                var key = new ModelKey(call.ModelId, call.Provider, call.Host);
                if (!_models.TryGetValue(key, out var model))
                {
                    model = new ModelAccumulator();
                    _models.Add(key, model);
                }

                model.Calls++;
                model.CostUsd += costUsd;
            }
        }

        private readonly record struct ModelKey(string ModelId, string Provider, string Host);

        private sealed class ModelAccumulator
        {
            public int Calls { get; set; }

            public decimal CostUsd { get; set; }
        }
    }
}
