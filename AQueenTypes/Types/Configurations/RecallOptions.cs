namespace AQueen.Types.Configurations
{
    // Config for the governed cross-run memory READ path (AB#746).
    public class RecallOptions
    {
        public const string SectionName = "Recall";

        // Default-OFF is load-bearing: with recall disabled the governed spine is
        // byte-identical to today (the GATE-B per-organ ablation flips only this).
        public bool Enabled { get; set; }

        public int MaxClaims { get; set; } = 10;
    }
}
