using System.Text.Json.Serialization;
using AQueen.Types.Enums;

namespace AQueen.Messages
{
    // ADR-0025 D0 Ship: what the owner did with a finished task's changes. No value (null) is
    // "not kept yet". The attribute pins the snake_case wire form, as for RunStatus.
    [JsonConverter(typeof(SnakeCaseLowerEnumConverter<ShipState>))]
    public enum ShipState
    {
        // Committed on a new branch named after the task; the folder is on that branch.
        Kept,

        // Undone: the folder's files are back as they were before the task.
        Discarded,
    }

    [JsonConverter(typeof(SnakeCaseLowerEnumConverter<ShipFileKind>))]
    public enum ShipFileKind
    {
        Changed,
        Created,
    }

    // A file the task itself changed or created, from the run's own records (compensation
    // log and ledger), never from git status. Path is relative to the run's folder.
    public class RunShipFileMessage
    {
        public string Path { get; set; }

        public ShipFileKind Kind { get; set; }
    }

    // GET /api/runs/{runId}/ship, and the 200 body of POST keep / discard.
    public class RunShipMessage
    {
        public string RunId { get; set; }

        // Null (omitted) while not kept yet.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ShipState? State { get; set; }

        // The task's branch and the branch the folder was on before Keep. Kept on the row
        // after a Discard of a kept task, for history.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string Branch { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string BaseBranch { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string Commit { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DateTimeOffset? ShippedAt { get; set; }

        public IReadOnlyList<RunShipFileMessage> Files { get; set; } = [];

        // While kept: the commands that publish the branch with the owner's own git and gh.
        // AQueen never runs them.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string PushCommand { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string PullRequestCommand { get; set; }

        // A plain-words caveat about what this Keep / Discard did not do (e.g. the pushed copy
        // of a deleted branch is still on the remote). Null (omitted) when there is none.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string Note { get; set; }
    }
}
