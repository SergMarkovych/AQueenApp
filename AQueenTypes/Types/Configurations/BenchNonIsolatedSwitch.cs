namespace AQueen.Types.Configurations
{
    // AB#715 Phase 3: the bench-only non-isolated Light-lane override. It exists ONLY as a host
    // command-line switch, never as configuration: run code under the owner's OS user can set User
    // env vars, so a config/env key would let it turn the override on for the next Development
    // host start. The host strips the switch from its args before the configuration providers see
    // them and registers the result as a singleton.
    public sealed record BenchNonIsolatedSwitch(bool Present)
    {
        public const string Argument = "--bench-non-isolated";

        public static BenchNonIsolatedSwitch Absent { get; } = new(false);

        public static BenchNonIsolatedSwitch FromArgs(string[] args, out string[] remaining)
        {
            ArgumentNullException.ThrowIfNull(args);
            if (Array.Exists(args, a => a is not null && a.StartsWith(Argument + "=", StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException(
                    $"{Argument} is a bare switch and takes no value; pass it alone to run the Light lane without run-code isolation (Development bench only).");
            }

            remaining = Array.FindAll(args, a => !string.Equals(a, Argument, StringComparison.Ordinal));
            return new BenchNonIsolatedSwitch(remaining.Length != args.Length);
        }
    }
}
