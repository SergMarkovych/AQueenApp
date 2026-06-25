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

        [Required]
        [StringLength(1000, MinimumLength = 1)]
        public string WorkingDir { get; set; }

        // Optional domain selector (ADR-0011). When present, the Planner seals a
        // DomainContext and the registered pack's rules are scored. Omitted by
        // domain-agnostic callers — back-compat.
        public string? DomainId { get; set; }

        public JsonElement? DomainPayload { get; set; }

        // AB#555: which orchestrator executes the run. Absent => Governed (the
        // full Queen pipeline) so existing callers are unchanged.
        public RunMode? RunMode { get; set; }
    }
}
