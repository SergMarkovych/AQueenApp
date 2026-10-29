using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using AQueen.Types.Enums;

namespace AQueen.Dto
{
    // POST /api/runs body. The agent is asked to satisfy Goal by operating
    // inside WorkingDir.
    public class RunRequestDto
    {
        [Required]
        [StringLength(2000, MinimumLength = 1)]
        public string Goal { get; set; }

        // Required unless ProjectId is set (the project supplies it), so presence is
        // checked by the facade rather than [Required]; empty / whitespace is absent.
        [StringLength(1000)]
        public string WorkingDir { get; set; }

        // Optional domain selector (ADR-0011). When present, the Planner seals a
        // DomainContext and the registered pack's rules are scored. Omitted by
        // domain-agnostic callers — back-compat.
        public string? DomainId { get; set; }

        public JsonElement? DomainPayload { get; set; }

        // AB#555: which orchestrator executes the run. Absent => Governed (the
        // full Queen pipeline) so existing callers are unchanged.
        public RunMode? RunMode { get; set; }

        // AB#744: the inbound Comms channel the run was started from, carried through
        // to the RunRecord so resume rebinds to it directly. Absent for HTTP-started
        // runs and existing callers.
        public string? ChannelId { get; set; }

        // AB#821: start the run for a project. The project supplies WorkingDir and
        // defaults ChannelId and RunMode; it must exist and not be archived.
        public string? ProjectId { get; set; }

        // AB#857: the finished run this one follows up on. Lineage only: the new run works
        // on the folder as that run left it, and the goal is this request's own.
        [StringLength(26)]
        public string? FollowsRunId { get; set; }

        // ADR-0025: what the owner asks for, "fix-bug" or "add-feature". Absent: a follow-up takes
        // the kind of the run it follows, any other run is fix-bug. add-feature needs
        // FeatureTasks:Enabled. Not length-checked here, so any unknown value gets the facade's
        // unknown-kind error.
        public string? Kind { get; set; }
    }
}
