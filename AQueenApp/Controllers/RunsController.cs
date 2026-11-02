using System.Text.Json;
using AQueen.App.BackgroundTasks;
using AQueen.App.Business.Run;
using AQueen.Dto;
using AQueen.Messages;
using AQueen.Types.Acceptance;
using AQueen.Types.Enums;
using Microsoft.AspNetCore.Mvc;

namespace AQueen.App.Controllers
{
    // AB#862: protected by the API-token fallback policy (AddApiTokenAuthentication).
    [ApiController]
    [Route("api/[controller]")]
    public class RunsController(IRunFacade runFacade, IShipFacade shipFacade, IRunChannelBinder channelBinder, RunAnnouncementQueue announcements) : ControllerBase
    {
        private const string ActiveStatusFilter = "active";
        private const string SecFetchSite = "Sec-Fetch-Site";
        internal const string IdempotencyKeyHeader = "Idempotency-Key";

        // The verdict's wire names (snake_case, as AcceptanceVerdict serializes), in any case
        // like the status filter.
        private static readonly Dictionary<string, AcceptanceVerdict> VerdictFilters = Enum.GetValues<AcceptanceVerdict>()
            .ToDictionary(v => JsonNamingPolicy.SnakeCaseLower.ConvertName(v.ToString()), StringComparer.OrdinalIgnoreCase);

        // POST /api/runs — register a run and return 202 + the run id.
        // Execution happens off-thread; poll GET /api/runs/{runId} for status.
        // AB#857: an Idempotency-Key header makes it repeatable — the same request with the
        // same key returns the run the first one started (202, replayed: true); the key
        // reused for a different request is 409.
        [HttpPost]
        public async Task<IActionResult> StartRun([FromBody] RunRequestDto request, [FromHeader(Name = IdempotencyKeyHeader)] string idempotencyKey = null)
        {
            var result = await runFacade.StartRunAsync(request, SourceOf(Request), idempotencyKey: idempotencyKey).ConfigureAwait(false);
            if (!result.IsSuccess)
            {
                return result.Error.Code is RunErrorCodes.IdempotencyKeyConflict or RunErrorCodes.ShipInProgress ? Conflict(result.Error) : BadRequest(result.Error);
            }

            // AB#806: a run started with a ChannelId reports to that Telegram channel
            // (topic, progress, completion) exactly like a /goal run. AB#821: the channel is
            // the one the run was registered with, which a run started for a project may
            // have taken from the project. AB#857: the binding is recorded here, before the
            // answer; its Comms calls (topic, start ack) run in the background, so neither a
            // slow Comms nor a client disconnect holds the start or leaves it half-bound. A
            // replayed start was bound by the request that started it.
            var channelId = result.Value.Replayed ? null : await runFacade.GetChannelIdAsync(result.Value.RunId).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(channelId))
            {
                channelBinder.Record(result.Value.RunId, request.Goal, channelId);
                announcements.Enqueue(new RunAnnouncement(result.Value.RunId, request.Goal, channelId));
            }

            return AcceptedAtAction(
                nameof(GetRun),
                new { runId = result.Value.RunId },
                result.Value);
        }

        // GET /api/runs — registered runs, most-recent-first. AB#821: ?projectId= keeps
        // the project's runs (empty for an unknown id); ?status=active keeps Pending /
        // Running runs. Any other status is 400. AB#839: ?verdict= (accepted | rejected |
        // review_queue) keeps the runs with that stored verdict; any other value is 400.
        [HttpGet]
        public async Task<IActionResult> GetRuns([FromQuery] string projectId = null, [FromQuery] string status = null, [FromQuery] string verdict = null)
        {
            var activeOnly = string.Equals(status, ActiveStatusFilter, StringComparison.OrdinalIgnoreCase);
            if (!activeOnly && !string.IsNullOrEmpty(status))
            {
                return BadRequest(new ResultError
                {
                    Code = RunErrorCodes.UnknownStatusFilter,
                    Message = $"status filter must be \"{ActiveStatusFilter}\": {status}",
                });
            }

            AcceptanceVerdict? verdictFilter = null;
            if (!string.IsNullOrEmpty(verdict))
            {
                if (!VerdictFilters.TryGetValue(verdict, out var wanted))
                {
                    return BadRequest(new ResultError
                    {
                        Code = RunErrorCodes.UnknownVerdictFilter,
                        Message = $"verdict filter must be one of {string.Join(", ", VerdictFilters.Keys)}: {verdict}",
                    });
                }

                verdictFilter = wanted;
            }

            var projectFilter = string.IsNullOrWhiteSpace(projectId) ? null : projectId;
            var result = await runFacade.GetRunsAsync(projectFilter, activeOnly, verdictFilter).ConfigureAwait(false);
            return result.IsSuccess ? Ok(result.Value) : BadRequest(result.Error);
        }

        // GET /api/runs/by-key/{idempotencyKey} — AB#857: the run a POST with this
        // Idempotency-Key started. 200, 404 when none did (yet).
        [HttpGet("by-key/{idempotencyKey}")]
        public async Task<IActionResult> GetRunByIdempotencyKey(string idempotencyKey)
        {
            var result = await runFacade.GetRunByIdempotencyKeyAsync(idempotencyKey).ConfigureAwait(false);
            return result.IsSuccess ? Ok(result.Value) : NotFound(result.Error);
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
        public async Task<IActionResult> GetLedger(string runId, CancellationToken ct)
        {
            var result = await runFacade.GetLedgerAsync(runId, ct).ConfigureAwait(false);
            return result.IsSuccess ? Ok(result.Value) : NotFound(result.Error);
        }

        // GET /api/runs/{runId}/contract — the sealed contract's criteria and budgets.
        // 200, 204 not sealed yet, 404 unknown run.
        [HttpGet("{runId}/contract")]
        public async Task<IActionResult> GetContract(string runId, CancellationToken ct)
        {
            var result = await runFacade.GetContractAsync(runId, ct).ConfigureAwait(false);
            return result.IsSuccess ? Ok(result.Value) : ToErrorResult(result.Error);
        }

        // GET /api/runs/{runId}/acceptance — the Critic's gate scores and verdict.
        // 200, 204 no decision (not judged yet, or an APrime run), 404 unknown run.
        [HttpGet("{runId}/acceptance")]
        public async Task<IActionResult> GetAcceptance(string runId, CancellationToken ct)
        {
            var result = await runFacade.GetAcceptanceAsync(runId, ct).ConfigureAwait(false);
            return result.IsSuccess ? Ok(result.Value) : ToErrorResult(result.Error);
        }

        // GET /api/runs/{runId}/agents — per-actor model-call activity, live while the
        // run executes. 200 (empty before the first call), 404 unknown run.
        [HttpGet("{runId}/agents")]
        public async Task<IActionResult> GetAgents(string runId, CancellationToken ct)
        {
            var result = await runFacade.GetAgentsAsync(runId, ct).ConfigureAwait(false);
            return result.IsSuccess ? Ok(result.Value) : ToErrorResult(result.Error);
        }

        // GET /api/runs/{runId}/proof — a feature run's per-test proof (AB#875), from the verified
        // ledger. 200, 204 none (every run but a proven feature run), 404 unknown run, 409 the
        // ledger does not verify.
        [HttpGet("{runId}/proof")]
        public async Task<IActionResult> GetFeatureProof(string runId, CancellationToken ct)
        {
            var result = await runFacade.GetFeatureProofAsync(runId, ct).ConfigureAwait(false);
            return result.IsSuccess ? Ok(result.Value) : ToErrorResult(result.Error);
        }

        // GET /api/runs/{runId}/diff — the run's file changes.
        // 200, 204 not captured yet, 404 unknown run.
        [HttpGet("{runId}/diff")]
        public async Task<IActionResult> GetDiff(string runId, CancellationToken ct)
        {
            var result = await runFacade.GetDiffAsync(runId, ct).ConfigureAwait(false);
            return result.IsSuccess ? Ok(result.Value) : ToErrorResult(result.Error);
        }

        // GET /api/runs/{runId}/progress — the pipeline stage the run is in (AB#814).
        // 200, 204 no stage recorded yet, 404 unknown run.
        [HttpGet("{runId}/progress")]
        public async Task<IActionResult> GetProgress(string runId, CancellationToken ct)
        {
            var result = await runFacade.GetProgressAsync(runId, ct).ConfigureAwait(false);
            return result.IsSuccess ? Ok(result.Value) : ToErrorResult(result.Error);
        }

        // POST /api/runs/{runId}/cancel — request cancellation of a Pending/Running
        // run. 202 with status Stopped when nothing was executing it, or Running when the
        // executor was signalled (poll for Stopped), 404 unknown run, 409 already terminal.
        [HttpPost("{runId}/cancel")]
        public async Task<IActionResult> CancelRun(string runId)
        {
            var result = await runFacade.CancelAsync(runId).ConfigureAwait(false);
            return result.IsSuccess ? Accepted(result.Value) : ToErrorResult(result.Error);
        }

        // POST /api/runs/{runId}/answer — answer the question the run is parked on.
        // 200 resumed, 400 blank answer, 404 unknown run, 409 no pending question.
        [HttpPost("{runId}/answer")]
        public async Task<IActionResult> AnswerRun(string runId, [FromBody] RunAnswerDto request)
        {
            var result = await runFacade.AnswerAsync(runId, request?.Answer).ConfigureAwait(false);
            return result.IsSuccess ? Ok() : ToErrorResult(result.Error);
        }

        // GET /api/runs/{runId}/ship — ADR-0025 Ship: the ship state and the files the task
        // changed or created. 200, 404 unknown run.
        [HttpGet("{runId}/ship")]
        public async Task<IActionResult> GetShip(string runId, CancellationToken ct)
        {
            var result = await shipFacade.GetShipAsync(runId, ct).ConfigureAwait(false);
            return result.IsSuccess ? Ok(result.Value) : ToErrorResult(result.Error);
        }

        // POST /api/runs/{runId}/keep — commit only the task's files on a new branch and leave
        // the folder on it. 200 (also for a run already kept: the same branch), 404 unknown run,
        // 409 refused with a plain reason (ERRRUN018: repeat with confirm: true).
        [HttpPost("{runId}/keep")]
        public async Task<IActionResult> KeepRun(string runId, [FromBody] RunShipRequestDto request = null, CancellationToken ct = default)
        {
            var result = await shipFacade.KeepAsync(runId, request?.Confirm == true, ct).ConfigureAwait(false);
            return result.IsSuccess ? Ok(result.Value) : ToErrorResult(result.Error);
        }

        // POST /api/runs/{runId}/discard — undo the task: restore its files, or for a kept task
        // switch back and delete its branch. Status codes as for keep.
        [HttpPost("{runId}/discard")]
        public async Task<IActionResult> DiscardRun(string runId, [FromBody] RunShipRequestDto request = null, CancellationToken ct = default)
        {
            var result = await shipFacade.DiscardAsync(runId, request?.Confirm == true, ct).ConfigureAwait(false);
            return result.IsSuccess ? Ok(result.Value) : ToErrorResult(result.Error);
        }

        // AB#836: browsers stamp every fetch with Sec-Fetch-Site, and the dashboard is the
        // only same-origin page; a request without it (curl, Helper, scripts) is an API caller.
        // Display only: CrossSiteApiRequestGuard has already refused cross-site writes.
        internal static RunSource SourceOf(HttpRequest request)
            => request is not null
                && request.Headers.TryGetValue(SecFetchSite, out var site)
                && string.Equals(site.ToString(), "same-origin", StringComparison.OrdinalIgnoreCase)
                    ? RunSource.Dashboard
                    : RunSource.Api;

        private IActionResult ToErrorResult(ResultError error) => error.Code switch
        {
            RunErrorCodes.NotFound => NotFound(error),
            RunErrorCodes.Conflict => Conflict(error),
            RunErrorCodes.OwnerChannelOnly => StatusCode(StatusCodes.Status403Forbidden, error),
            RunErrorCodes.NotAvailable => NoContent(),
            RunErrorCodes.ProofUnverified => Conflict(error),
            { } code when RunErrorCodes.IsShipRefusal(code) => Conflict(error),
            _ => BadRequest(error),
        };
    }
}
