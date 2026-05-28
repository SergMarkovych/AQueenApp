using AQueen.Types.Enums;

namespace AQueen.Types.Configurations
{
    // Config for the human-in-the-loop approval gate (T7 / AB#226). Default-OFF:
    // an empty RequireApprovalForActionKinds means no action is gated, so the
    // observe-decide-act loop runs exactly as before and existing tests are
    // unaffected. Populate the list to require Comms human approval before the
    // engine dispatches actions of those kinds.
    public class ApprovalOptions
    {
        public const string SectionName = "Approval";

        // Action kinds that require human approval before dispatch. Empty = gate off.
        public List<ActionKind> RequireApprovalForActionKinds { get; set; } = [];

        // Opaque routing hints passed straight through to Comms on the
        // ApprovalRequest. Comms is domain-blind; these select a channel /
        // policy on the Comms side and carry no AQueen domain meaning.
        public string ChannelId { get; set; } = string.Empty;

        public string PolicyName { get; set; } = string.Empty;
    }
}
