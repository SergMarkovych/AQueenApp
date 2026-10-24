using System.Collections;
using AQueen.App.Engine.Runtime;

namespace AQueen.App.Engine.ModelGateway;

internal static class ClaudeCliIsolation
{
    internal const string EmptyMcpConfig = """{"mcpServers":{}}""";

    internal static IReadOnlyList<string> Arguments { get; } =
        ["--strict-mcp-config", "--mcp-config", EmptyMcpConfig, "--setting-sources", string.Empty, "--no-session-persistence"];

    internal static Dictionary<string, string?> BuildEnvironment(IDictionary source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var environment = new Dictionary<string, string?>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (DictionaryEntry entry in source)
        {
            if (entry.Key is string name && !ChildEnvironment.IsSecretForClaudeCli(name))
            {
                environment[name] = entry.Value as string;
            }
        }

        return environment;
    }

    internal static void ApplyEnvironment(IDictionary<string, string?> target, IReadOnlyDictionary<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(environment);
        target.Clear();
        foreach (var (name, value) in environment)
        {
            target[name] = value;
        }
    }
}
