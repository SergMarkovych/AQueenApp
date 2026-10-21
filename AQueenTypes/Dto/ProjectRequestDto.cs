using AQueen.Types.Enums;

namespace AQueen.Dto
{
    // AB#821: POST /api/projects and PUT /api/projects/{projectId} body. Validated by
    // the project facade (not data annotations) so every rejection carries its
    // ERRPRJ / ERRRUN code. PUT replaces the whole project: an omitted ChannelId
    // clears it, an omitted DefaultRunMode resets it to Governed and an omitted
    // DefaultRiskHint or PauseTtlDays clears it.
    public class ProjectRequestDto
    {
        // Required; trimmed and NFC-normalized, 1..100 characters, no control or
        // invisible formatting characters, unique (case-insensitive) among
        // non-archived projects.
        public string Name { get; set; }

        // Required; an absolute path to a local folder (network / UNC paths are
        // refused) that passes the run working-dir policy and is unique among
        // non-archived projects (a junction / symlink and its target are the same
        // directory).
        public string WorkingDir { get; set; }

        // Optional owner Comms channel (at most 100 characters) runs default to.
        public string? ChannelId { get; set; }

        // Optional; absent => Governed.
        public RunMode? DefaultRunMode { get; set; }

        // ADR-0023: optional owner risk hint (low | medium | high) for runs started for the
        // project; absent => no hint. Project-level only: a run request carries no risk field.
        public RiskClass? DefaultRiskHint { get; set; }

        // ADR-0021 D3: optional days (1..365) a run started for the project stays Paused
        // after an unanswered question before it stops; absent => 7.
        public int? PauseTtlDays { get; set; }
    }
}
