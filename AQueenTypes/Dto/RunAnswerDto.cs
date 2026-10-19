namespace AQueen.Dto
{
    // POST /api/runs/{runId}/answer body (AB#805): the owner's free-text answer to
    // the question the run is parked on. Emptiness is validated by the facade so
    // the HTTP and in-process paths reject it identically.
    public class RunAnswerDto
    {
        public string Answer { get; set; }
    }
}
