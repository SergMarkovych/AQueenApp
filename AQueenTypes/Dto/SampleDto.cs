using System.ComponentModel.DataAnnotations;

namespace AQueen.Dto
{
    public class SampleUpsertRequestDto
    {
        [Required]
        [StringLength(50)]
        public string Code { get; set; }

        [StringLength(500)]
        public string Description { get; set; }
    }
}
