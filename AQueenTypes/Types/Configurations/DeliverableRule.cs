namespace AQueen.Types.Configurations
{
    public enum DeliverableKind
    {
        Artifact,
        Test,
        Refactor,
    }

    public class DeliverableRule
    {
        public string Name { get; set; } = string.Empty;

        public DeliverableKind Kind { get; set; }

        public string[] IntentTerms { get; set; } = [];

        public string[] CoverageTerms { get; set; } = [];
    }
}
