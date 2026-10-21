using AQueen.App.Engine.Deliberation;
using AQueen.Types.Enums;
using AQueen.Types.Ids;

namespace AQueen.Tests.TestBase
{
    // ADR-0023: the same owner hint for every run, or none.
    internal sealed class FixedRiskHint(RiskClass? hint) : IRunRiskHintSource
    {
        public static FixedRiskHint None { get; } = new(null);

        public RiskClass? OwnerHintFor(Ulid runId) => hint;
    }

    internal sealed class ThrowingRiskHint : IRunRiskHintSource
    {
        public RiskClass? OwnerHintFor(Ulid runId) => throw new InvalidOperationException("project store unavailable");
    }
}
