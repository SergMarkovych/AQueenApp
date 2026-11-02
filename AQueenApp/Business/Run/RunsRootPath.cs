using AQueen.Types.Configurations;

namespace AQueen.App.Business.Run
{
    // AB#820: the one runs root. Every writer of run records (RunStore, FileContentStore,
    // JsonlAuditor, JsonlModelBodyCapturer) and the ledger-key verbs use Real, and the working-dir
    // policy refuses any run folder that overlaps it. Full is the configured path made absolute
    // with no link followed (WorkingDirPolicy.FullPathOf); Real has every symlink / junction
    // chased (WorkingDirPolicy.RealPathOf). Both are kept: a folder reaching the records through
    // a link overlaps Real, and a folder holding a linked root (Full is a junction elsewhere)
    // overlaps Full. A root that cannot be resolved stops startup.
    public sealed class RunsRootPath
    {
        private RunsRootPath(string full, string real)
        {
            Full = full;
            Real = real;
        }

        public string Full { get; }

        public string Real { get; }

        public static RunsRootPath Resolve(RunsRootOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            if (RunsRootOptions.Validate(options) is { } invalid)
            {
                throw new InvalidOperationException(invalid);
            }

            var root = options.RootOrDefault;
            var full = WorkingDirPolicy.FullPathOf(root);
            var real = WorkingDirPolicy.RealPathOf(root);
            if (full is null || real is null)
            {
                throw new InvalidOperationException(
                    $"{RunsRootOptions.SectionName}:{nameof(RunsRootOptions.Root)} '{root}' cannot be resolved to a real path.");
            }

            return new RunsRootPath(full, real);
        }

        public override string ToString() => Real;
    }
}
