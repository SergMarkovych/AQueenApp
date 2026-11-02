using AQueen.Types.Configurations;

namespace AQueen.App.Business.Run
{
    // AB#820: the one runs root. Every writer of run records (RunStore, FileContentStore,
    // JsonlAuditor, JsonlModelBodyCapturer) and the ledger-key verbs use Real, and the working-dir
    // policy refuses any run folder that overlaps it. Real is the absolute path with every
    // symlink / junction chased (WorkingDirPolicy.RealPathOf), so a run folder that reaches the
    // records through a link is still recognised. A root that cannot be resolved stops startup.
    public sealed class RunsRootPath
    {
        private RunsRootPath(string real) => Real = real;

        public string Real { get; }

        public static RunsRootPath Resolve(RunsRootOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            if (RunsRootOptions.Validate(options) is { } invalid)
            {
                throw new InvalidOperationException(invalid);
            }

            var root = options.RootOrDefault;
            var real = WorkingDirPolicy.RealPathOf(root);
            if (real is null)
            {
                throw new InvalidOperationException(
                    $"{RunsRootOptions.SectionName}:{nameof(RunsRootOptions.Root)} '{root}' cannot be resolved to a real path.");
            }

            return new RunsRootPath(real);
        }

        public override string ToString() => Real;
    }
}
