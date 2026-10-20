using System.Buffers;

namespace AQueen.Types.Configurations
{
    // What an aqueen-fixture.json may make a run copy and execute (AB#818). Its
    // referenceTestsSource is copied into the working dir only from inside one of
    // HoldoutRoots, and its referenceTestsCommand runs only when the executable and
    // verb match an AllowedCommands entry. Empty HoldoutRoots = fixture reference
    // tests are refused (fail closed). Empty AllowedCommands = "dotnet test".
    // Configured = every root must be an absolute local path and every command
    // exactly "<executable> <verb>", or the host fails at boot (ValidateOnStart).
    // A root that does not exist yet is accepted and admits nothing until it does.
    public class ReferenceTestsOptions
    {
        public const string SectionName = "ReferenceTests";

        public const string DefaultAllowedCommand = "dotnet test";

        private static readonly SearchValues<char> ShellMetacharacters = SearchValues.Create("&|;<>()$`'\"!^%*?{}[]~@");

        public List<string> HoldoutRoots { get; set; } = [];

        public List<string> AllowedCommands { get; set; } = [];

        // Null when usable; otherwise names the first bad entry.
        public static string Validate(ReferenceTestsOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            foreach (var root in options.HoldoutRoots ?? [])
            {
                if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
                {
                    return $"{SectionName}:{nameof(HoldoutRoots)} entry '{root}' is not an absolute path.";
                }

                if (root.StartsWith(@"\\", StringComparison.Ordinal) || root.StartsWith("//", StringComparison.Ordinal))
                {
                    return $"{SectionName}:{nameof(HoldoutRoots)} entry '{root}' is a network or device path.";
                }
            }

            foreach (var command in options.AllowedCommands ?? [])
            {
                if (!TryParseCommand(command, out _, out _))
                {
                    return $"{SectionName}:{nameof(AllowedCommands)} entry '{command}' must be exactly '<executable> <verb>' with a bare executable name and no shell characters.";
                }
            }

            return null;
        }

        // The allowlist entries in effect: the configured ones, or "dotnet test".
        public static IReadOnlyList<string> EffectiveAllowedCommands(ReferenceTestsOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            return options.AllowedCommands is { Count: > 0 } configured ? configured : [DefaultAllowedCommand];
        }

        // An entry is two whitespace-separated tokens, the executable a bare name (no
        // directory or drive part), so it only matches a fixture command naming the
        // same bare executable.
        public static bool TryParseCommand(string command, out string executable, out string verb)
        {
            executable = null;
            verb = null;
            if (string.IsNullOrWhiteSpace(command))
            {
                return false;
            }

            var tokens = command.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length != 2)
            {
                return false;
            }

            if (tokens[0].IndexOfAny(['/', '\\', ':']) >= 0 || tokens[0].StartsWith('.') || ContainsShellMetacharacter(tokens[0]) || ContainsShellMetacharacter(tokens[1]))
            {
                return false;
            }

            executable = tokens[0];
            verb = tokens[1];
            return true;
        }

        public static bool ContainsShellMetacharacter(string token)
        {
            ArgumentNullException.ThrowIfNull(token);
            return token.AsSpan().ContainsAny(ShellMetacharacters) || token.Any(char.IsControl);
        }
    }
}
