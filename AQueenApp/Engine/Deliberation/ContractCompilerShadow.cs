using System.Diagnostics;
using System.Globalization;
using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Persistence;
using AQueen.Types;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.Deliberation;

// ADR-0022 Phase 3 shadow: compiles the goal non-interactively (ClarifyRounds = 0, nobody is
// asked) with its own gateway decorator, timeout and cost cap, then writes the would-be
// outcome and its semantic diff against Plan's contract to compile-shadow.json. Every
// failure becomes a record (Failed / TimedOut / BudgetExhausted); only the run's own
// cancellation propagates, which the run would observe at its next await under Off anyway.
public sealed class ContractCompilerShadow(
    IModelGateway gateway,
    Planner planner,
    RunStore runStore,
    IKnownTestsLister knownTestsLister,
    IOptions<ContractCompilerOptions> options,
    ILogger<ContractCompiler> compilerLogger,
    ILogger<ContractCompilerShadow> logger) : IContractCompilerShadow
{
    public async Task ObserveAsync(
        Ulid runId,
        string goal,
        string workingDir,
        DomainContext domain,
        ExecutionContract planContract,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(planContract);

        // A resumed run re-enters deliberation; its counterfactual is already on disk.
        if (File.Exists(Path.Combine(runStore.RunDirectory(runId), CompileShadowRecord.FileName)))
        {
            return;
        }

        var started = Stopwatch.GetTimestamp();
        var settings = options.Value;
        var shadowGateway = new ShadowModelGateway(gateway, settings.ShadowCostBudgetUsd);
        var pinned = 0;
        CompileShadowRecord record;
        try
        {
            // ADR-0022 Phase 4: the working dir's tests, so a --filter naming one can be checked.
            // The listing and the compile share ONE ShadowTimeout budget, so the shadow never
            // holds the run longer than that before the Ant starts.
            var budget = settings.ShadowTimeout;
            var listing = await WithinAsync(
                token => knownTestsLister.ListAsync(planContract.Environment.TestCommand, workingDir, budget, token),
                budget,
                ct).ConfigureAwait(false);
            var context = new CompileContext
            {
                PinnedCriteria = planner.PinnedCriteria(workingDir, runId),
                KnownTests = listing.Tests,
                KnownTestsUnavailable = !(listing.Listed && listing.Tests.Count > 0),
            };
            pinned = context.PinnedCriteria.Count;
            var compiler = new ContractCompiler(shadowGateway, planner, options, compilerLogger);
            var remaining = budget - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
            {
                throw new TimeoutException("the test listing used the whole shadow budget");
            }
            var outcome = await WithinAsync(
                token => compiler.CompileAsync(goal, workingDir, runId, domain, context, token),
                remaining,
                ct).ConfigureAwait(false);
            record = Describe(outcome, planContract);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException)
        {
            record = Unobserved(CompileShadowStatus.TimedOut, null, planContract);
        }
        catch (Exception ex)
        {
            var status = shadowGateway.Exhausted ? CompileShadowStatus.BudgetExhausted : CompileShadowStatus.Failed;
            logger.LogWarning(ex, "Compiler shadow for run {RunId} produced no outcome ({ShadowStatus}); the run is unaffected.", runId, status);
            record = Unobserved(status, ex.GetType().Name, planContract);
        }

        record = record with
        {
            RunId = runId,
            ModelCalls = shadowGateway.Calls,
            Cost = new Money("USD", shadowGateway.SpentUsd.ToString("0.00####", CultureInfo.InvariantCulture)),
            DurationMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            PinnedCriteria = pinned,
            BaselineCaptured = false,
        };

        logger.LogInformation(
            "Compiler shadow for run {RunId}: {ShadowStatus}, parity {ShadowParity}, {DifferenceCount} difference(s), {ModelCalls} call(s).",
            runId, record.Status, record.Parity, record.Differences.Count, record.ModelCalls);

        try
        {
            await runStore.WriteCompileShadowAsync(record, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Writing the compiler shadow record for run {RunId} failed; the run is unaffected.", runId);
        }
    }

    // WaitAsync bounds the wait even when a gateway ignores cancellation. A compile still
    // running past the bound is cancelled and left to finish alone; its fault is observed so
    // it never surfaces as an unobserved task exception.
    internal static async Task<T> WithinAsync<T>(
        Func<CancellationToken, Task<T>> work,
        TimeSpan timeout,
        CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var task = work(cts.Token);
        try
        {
            return await task.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        finally
        {
            if (!task.IsCompleted)
            {
                await cts.CancelAsync().ConfigureAwait(false);
                _ = task.ContinueWith(
                    static t => _ = t.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
    }

    internal static CompileShadowRecord Describe(CompileOutcome outcome, ExecutionContract planContract)
    {
        var planCriteria = ContractSemanticIdentity.CriterionSet(planContract.SuccessCriteria);
        return outcome switch
        {
            CompileOutcome.Compiled compiled => CompiledRecord(compiled.Contract, planContract, planCriteria),
            CompileOutcome.Clarify clarify => new CompileShadowRecord
            {
                Status = CompileShadowStatus.Clarify,
                Parity = false,
                PlanCriteria = planCriteria,
                Questions = clarify.Questions,
                Triggers = clarify.Triggers,
            },
            CompileOutcome.Refused refused => new CompileShadowRecord
            {
                Status = CompileShadowStatus.Refused,
                Parity = false,
                PlanCriteria = planCriteria,
                RefusalCode = refused.Code,
                RefusalDetail = refused.Detail,
            },
            _ => throw new InvalidOperationException($"compile outcome {outcome?.GetType().Name ?? "null"} is outside the ADR-0022 catalogue"),
        };
    }

    private static CompileShadowRecord CompiledRecord(ExecutionContract compiled, ExecutionContract planContract, IReadOnlyList<string> planCriteria)
    {
        var differences = ContractSemanticIdentity.Differences(compiled, planContract);
        return new CompileShadowRecord
        {
            Status = CompileShadowStatus.Compiled,
            Parity = differences.Count == 0,
            Differences = differences,
            PlanCriteria = planCriteria,
            CompiledCriteria = ContractSemanticIdentity.CriterionSet(compiled.SuccessCriteria),
        };
    }

    private static CompileShadowRecord Unobserved(CompileShadowStatus status, string errorType, ExecutionContract planContract) => new()
    {
        Status = status,
        Parity = null,
        PlanCriteria = ContractSemanticIdentity.CriterionSet(planContract.SuccessCriteria),
        ErrorType = errorType,
    };
}
