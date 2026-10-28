using AQueen.Types.Enums;

namespace AQueen.Types.Contracts;

// AB#867: which action kinds a gate list actually gates. create_file writes a file just
// as the edit tools do, so a list that names edit_file or replace_in_file gates
// create_file too: an owner who gates edits must not see new files land ungated. The
// implication runs one way only; listing create_file does not gate the edit tools.
// Used for the owner approval gate (ApprovalOptions) and the contract's human-gate
// policy (Rule of Two).
public static class ApprovalGating
{
    private static readonly ActionKind[] ImpliesCreateFile = [ActionKind.EditFile, ActionKind.ReplaceInFile];

    public static bool IsGated(IEnumerable<ActionKind> gatedKinds, ActionKind kind)
    {
        ArgumentNullException.ThrowIfNull(gatedKinds);
        var listed = gatedKinds as IReadOnlyCollection<ActionKind> ?? [.. gatedKinds];
        return listed.Contains(kind)
            || (kind == ActionKind.CreateFile && listed.Any(ImpliesCreateFile.Contains));
    }

    // The listed kinds plus the ones they imply, for logging the effective gate.
    public static IReadOnlyList<ActionKind> Effective(IEnumerable<ActionKind> gatedKinds)
    {
        ArgumentNullException.ThrowIfNull(gatedKinds);
        var listed = gatedKinds as IReadOnlyCollection<ActionKind> ?? [.. gatedKinds];
        return [.. Enum.GetValues<ActionKind>().Where(kind => IsGated(listed, kind))];
    }
}
