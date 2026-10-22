using System.Globalization;

namespace AQueen.Types.Configurations
{
    // Per-run budget defaults sealed into every ExecutionContract (governed Planner
    // and the A-prime baseline alike, so the B-minus-A-prime comparison keeps one
    // resource envelope). The defaults reproduce the original hardcoded values.
    // CostBudgetUsd is measured against the provider-reported cost, which for
    // claude-cli is a notional figure under subscription auth, so a provider change
    // can need a different cap.
    public class ContractBudgetOptions
    {
        public const string SectionName = "ContractBudgets";

        public decimal CostBudgetUsd { get; set; } = 1.00m;

        public int TimeoutMinutes { get; set; } = 5;

        // AB#843: the cap on one success-criterion command run; a run is also bounded by the
        // run's remaining time limit.
        public int CriterionRunTimeoutMinutes { get; set; } = 10;

        // Null when usable; otherwise why the values would seal a contract that
        // stops on its first step or never stops on cost.
        public static string? Validate(ContractBudgetOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            if (options.CostBudgetUsd <= 0m)
            {
                return $"{SectionName}:CostBudgetUsd must be positive; got {options.CostBudgetUsd.ToString(CultureInfo.InvariantCulture)}.";
            }
            if (options.TimeoutMinutes <= 0)
            {
                return $"{SectionName}:TimeoutMinutes must be positive; got {options.TimeoutMinutes.ToString(CultureInfo.InvariantCulture)}.";
            }
            if (options.CriterionRunTimeoutMinutes <= 0)
            {
                return $"{SectionName}:CriterionRunTimeoutMinutes must be positive; got {options.CriterionRunTimeoutMinutes.ToString(CultureInfo.InvariantCulture)}.";
            }
            return null;
        }

        // Never rounds: a sub-cent cap must not seal as "0.00" (enforced as zero).
        public string FormatCostBudgetUsd()
            => CostBudgetUsd.ToString("0.00##########", CultureInfo.InvariantCulture);

        public TimeSpan Timeout => TimeSpan.FromMinutes(TimeoutMinutes);

        public TimeSpan CriterionRunTimeout => TimeSpan.FromMinutes(CriterionRunTimeoutMinutes);
    }
}
