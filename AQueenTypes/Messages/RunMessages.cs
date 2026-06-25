using System.Text.Json.Serialization;
using AQueen.Types;
using AQueen.Types.Enums;

namespace AQueen.Messages
{
    // Lifecycle status of a run as seen over the HTTP surface. Adds Pending /
    // Running on top of the engine's terminal OutcomeResult states. The
    // attribute converter pins the wire form to snake_case regardless of the
    // (de)serializer's options, so the API and the typed Helper client agree.
    [JsonConverter(typeof(SnakeCaseLowerEnumConverter<RunStatus>))]
    public enum RunStatus
    {
        Pending,
        Running,
        Succeeded,
        Failed,
        Stopped,
    }

    // 202 Accepted body for POST /api/runs.
    public class RunAcceptedMessage
    {
        public string RunId { get; set; }

        public RunStatus Status { get; set; }
    }

    // GET /api/runs/{runId} body. Outcome and Error are populated only once
    // the run reaches a terminal state.
    public class RunMessage
    {
        public string RunId { get; set; }

        public RunStatus Status { get; set; }

        public string Goal { get; set; }

        public string WorkingDir { get; set; }

        // AB#555: which path executed — Governed (full spine) or APrime
        // (scaffolded-ungoverned baseline). Lets run history tell them apart.
        public AQueen.Types.Enums.RunMode Mode { get; set; }

        public DateTimeOffset CreatedAt { get; set; }

        // Set when the run finished (Succeeded / Failed / Stopped via the engine).
        public Outcome Outcome { get; set; }

        // Set when the background execution itself threw before producing an Outcome.
        public string Error { get; set; }
    }
}
