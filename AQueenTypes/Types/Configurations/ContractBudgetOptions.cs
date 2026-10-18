namespace AQueen.Types.Configurations
{
    // Per-run budget defaults the Planner seals into every ExecutionContract. The
    // defaults reproduce the original hardcoded values. CostBudgetUsd is measured
    // against the provider-reported cost, which for claude-cli is a notional figure
    // under subscription auth, so a provider change can need a different cap.
    public class ContractBudgetOptions
    {
        public const string SectionName = "ContractBudgets";

        public decimal CostBudgetUsd { get; set; } = 1.00m;

        public int TimeoutMinutes { get; set; } = 5;
    }
}
