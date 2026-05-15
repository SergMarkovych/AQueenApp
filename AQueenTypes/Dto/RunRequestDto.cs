using System.ComponentModel.DataAnnotations;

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
    }
}
