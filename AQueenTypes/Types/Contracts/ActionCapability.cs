using System.Collections.ObjectModel;
using AQueen.Types.Enums;

namespace AQueen.Types.Contracts;

[Flags]
public enum ActionCapability
{
    None = 0,
    ReadsUntrustedInput = 1,
    AccessesSensitiveSystems = 2,
    ChangesExternalState = 4,
    Network = 8,
    WritesOutsideWorkspace = 16,
    Destructive = 32,
}

public static class ActionCapabilityTable
{
    public const ActionCapability FailClosed =
        ActionCapability.ReadsUntrustedInput
        | ActionCapability.AccessesSensitiveSystems
        | ActionCapability.ChangesExternalState
        | ActionCapability.Network
        | ActionCapability.WritesOutsideWorkspace
        | ActionCapability.Destructive;

    public static IReadOnlyDictionary<ActionKind, ActionCapability> Default { get; } =
        new ReadOnlyDictionary<ActionKind, ActionCapability>(new Dictionary<ActionKind, ActionCapability>
        {
            [ActionKind.ReadFile] = ActionCapability.ReadsUntrustedInput,
            [ActionKind.ListFiles] = ActionCapability.ReadsUntrustedInput,
            [ActionKind.RunTests] = ActionCapability.ReadsUntrustedInput,
            [ActionKind.EditFile] = ActionCapability.None,
            [ActionKind.ReplaceInFile] = ActionCapability.None,
            [ActionKind.CreateFile] = ActionCapability.None,
            [ActionKind.AskOwner] = ActionCapability.ChangesExternalState,
        });

    public static ActionCapability Of(ActionKind kind, IReadOnlyDictionary<ActionKind, ActionCapability> table)
    {
        ArgumentNullException.ThrowIfNull(table);
        return table.TryGetValue(kind, out var capabilities) ? capabilities : FailClosed;
    }

    public static ActionCapability Granted(
        IEnumerable<ActionDescriptor> actions,
        IReadOnlyDictionary<ActionKind, ActionCapability> table)
    {
        ArgumentNullException.ThrowIfNull(actions);
        return actions.Aggregate(ActionCapability.None, (granted, action) => granted | Of(action.Kind, table));
    }
}
