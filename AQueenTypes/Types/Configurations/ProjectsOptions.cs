namespace AQueen.Types.Configurations
{
    // AB#826: the project listing's bound. GET /api/projects returns at most MaxListed projects,
    // non-archived ones first, each group most recently created first.
    public class ProjectsOptions
    {
        public const string SectionName = "Projects";

        public const int DefaultMaxListed = 500;

        public int MaxListed { get; set; } = DefaultMaxListed;

        // Null when usable; otherwise names the bad setting.
        public static string Validate(ProjectsOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            return options.MaxListed >= 1
                ? null
                : $"{SectionName}:{nameof(MaxListed)} must be at least 1; got {options.MaxListed}.";
        }
    }
}
