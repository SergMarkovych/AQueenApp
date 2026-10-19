using AQueen.Types.Enums;

namespace AQueen.Dto
{
    // AB#821: POST /api/projects and PUT /api/projects/{projectId} body. Validated by
    // the project facade (not data annotations) so every rejection carries its
    // ERRPRJ / ERRRUN code. PUT replaces the whole project: an omitted ChannelId
    // clears it and an omitted DefaultRunMode resets it to Governed.
    public class ProjectRequestDto
    {
        // Required; trimmed, 1..100 characters, unique (case-insensitive) among
        // non-archived projects.
        public string Name { get; set; }

        // Required; must pass the run working-dir policy and be unique among
        // non-archived projects.
        public string WorkingDir { get; set; }

        // Optional owner Comms channel (at most 100 characters) runs default to.
        public string? ChannelId { get; set; }

        // Optional; absent => Governed.
        public RunMode? DefaultRunMode { get; set; }
    }
}
