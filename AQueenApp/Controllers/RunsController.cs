using AQueen.App.BackgroundTasks;
using AQueen.App.Business.Run;
using AQueen.Dto;
using Microsoft.AspNetCore.Mvc;

namespace AQueen.App.Controllers
{
    // TODO: protect endpoints once an authentication scheme is wired in
    //       ServiceExtensions.cs, then add [Authorize] here.
    [ApiController]
    [Route("api/[controller]")]
    public class RunsController(IRunFacade runFacade, IRunChannelBinder channelBinder) : ControllerBase
    {
        // POST /api/runs — register a run and return 202 + the run id.
        // Execution happens off-thread; poll GET /api/runs/{runId} for status.
        [HttpPost]
        public async Task<IActionResult> StartRun([FromBody] RunRequestDto request)
        {
            var result = await runFacade.StartRunAsync(request).ConfigureAwait(false);
            if (!result.IsSuccess)
            {
                return BadRequest(result.Error);
            }

            // AB#806: a run started with a ChannelId reports to that Telegram channel
            // (topic, progress, completion) exactly like a /goal run. Not tied to the
            // request: a client disconnect must not leave the run half-bound.
            if (!string.IsNullOrWhiteSpace(request.ChannelId))
            {
                await channelBinder.BindAsync(result.Value.RunId, request.Goal, request.ChannelId, CancellationToken.None)
                    .ConfigureAwait(false);
            }

            return AcceptedAtAction(
                nameof(GetRun),
                new { runId = result.Value.RunId },
                result.Value);
        }

        // GET /api/runs — all registered runs, most-recent-first.
        [HttpGet]
        public async Task<IActionResult> GetRuns()
        {
            var result = await runFacade.GetRunsAsync().ConfigureAwait(false);
            return result.IsSuccess ? Ok(result.Value) : BadRequest(result.Error);
        }

        // GET /api/runs/{runId} — current status; Outcome is populated once terminal.
        [HttpGet("{runId}")]
        public async Task<IActionResult> GetRun(string runId)
        {
            var result = await runFacade.GetRunAsync(runId).ConfigureAwait(false);
            return result.IsSuccess ? Ok(result.Value) : NotFound(result.Error);
        }

        // GET /api/runs/{runId}/ledger — the run's ExecutionLedger entries.
        [HttpGet("{runId}/ledger")]
        public async Task<IActionResult> GetLedger(string runId)
        {
            var result = await runFacade.GetLedgerAsync(runId).ConfigureAwait(false);
            return result.IsSuccess ? Ok(result.Value) : NotFound(result.Error);
        }
    }
}
