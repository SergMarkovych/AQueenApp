using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.BackgroundTasks;
using AQueen.App.Engine.Ants;
using AQueen.App.Engine.Baseline;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Repair;
using AQueen.App.Engine.Runtime;
using AQueen.Tests.TestBase;
using AQueen.Types;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Memory;
using AQueen.Types.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // ADR-0022 Phase 3 (AB#766): the compiler runs beside Planner.Plan in Shadow mode and is
    // recorded in compile-shadow.json, but never acted on. Each Shadow run is compared with an
    // Off run of the same scripted Ant: the Ant must receive the same contract, contract.json
    // must be Plan's, and outcome.json must match byte for byte once the per-run ids are masked.
    [TestClass]
    public class CompilerShadowTests
    {
        private const string Goal = "Make the failing tests pass. Do not modify any file under tests/.";
        private const string ShadowActor = "compiler-shadow";

        private string _runsRoot;

        [TestInitialize]
        public void Setup()
        {
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-shadow-{Guid.NewGuid():N}");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try
            {
                Directory.Delete(_runsRoot, recursive: true);
            }
            catch (DirectoryNotFoundException)
            {
            }
            catch (IOException)
            {
            }
        }

        [TestMethod]
        public async Task Off_NeverInvokesTheShadow_AndWritesNoShadowArtifact()
        {
            // Retrieve
            var shadow = new CountingShadow();

            // Capture
            var run = await RunAsync(ContractCompilerMode.Off, (_, _) => shadow).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, shadow.Calls, "Off must not reach the shadow at all");
            Assert.IsFalse(File.Exists(Path.Combine(run.RunDir, CompileShadowRecord.FileName)));
            CollectionAssert.DoesNotContain(run.Gateway.Actors.ToList(), ShadowActor);
        }

        [TestMethod]
        public async Task Off_WithTheRealShadowWired_MakesNoCompilerCall()
        {
            // Retrieve
            var compileCalls = 0;

            // Capture
            var run = await RunAsync(
                ContractCompilerMode.Off,
                RealShadow(),
                (_, _) =>
                {
                    Interlocked.Increment(ref compileCalls);
                    return Task.FromResult(ContractCompilerTests.CompileResponse(ContractCompilerTests.ValidDraft()));
                }).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, compileCalls);
            CollectionAssert.AreEqual(new[] { "critic" }, run.Gateway.Actors.ToArray(), "Off makes exactly the calls main makes");
            Assert.IsFalse(File.Exists(Path.Combine(run.RunDir, CompileShadowRecord.FileName)));
        }

        [TestMethod]
        public async Task Shadow_DivergentCompile_RecordsOutcomeAndDiff_AndExecutionIsUnchanged()
        {
            // Retrieve
            var off = await RunAsync(ContractCompilerMode.Off, RealShadow(), Compiles(TestsPassOnlyDraft())).ConfigureAwait(false);

            // Capture
            var shadow = await RunAsync(ContractCompilerMode.Shadow, RealShadow(), Compiles(TestsPassOnlyDraft())).ConfigureAwait(false);

            // Assert
            var record = await ReadRecordAsync(shadow.RunDir).ConfigureAwait(false);
            Assert.AreEqual(CompileShadowStatus.Compiled, record.Status);
            Assert.IsFalse(record.Parity.GetValueOrDefault(true), "a contract with a different criterion set is not parity");
            var raw = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(shadow.RunDir, CompileShadowRecord.FileName)).ConfigureAwait(false))!.AsObject();
            Assert.AreEqual(1, raw["schemaVersion"]?.GetValue<int>(), "the bench reader accepts only known schema versions");
            Assert.AreEqual(Path.GetFileName(shadow.RunDir), raw["runId"]?.GetValue<string>(), "the bench reader rejects a record naming another run");
            Assert.IsTrue(record.Differences.Any(d => d.StartsWith("criteria:", StringComparison.Ordinal)), string.Join(" | ", record.Differences));
            CollectionAssert.AreEquivalent(
                ContractSemanticIdentity.CriterionSet(shadow.Ant.Contract.SuccessCriteria).ToArray(),
                record.PlanCriteria.ToArray());
            Assert.IsNotNull(record.CompiledCriteria);
            Assert.AreEqual(1, record.ModelCalls);
            Assert.AreEqual(1, shadow.Gateway.Actors.Count(a => a == ShadowActor), "the compile call is tagged compiler-shadow");
            await AssertSameExecutionAsync(off, shadow).ConfigureAwait(false);
        }

        [TestMethod]
        public async Task Shadow_ListedTests_ReachTheCompile_SoAnExistingTestFilterCompiles()
        {
            // Retrieve
            var draft = new JsonObject
            {
                ["goal"] = "make the failing OrderTotalTests pass",
                ["successCriteria"] = new JsonArray
                {
                    ContractCompilerTests.Criterion("order-total-tests", "the OrderTotalTests pass", ContractCompilerTests.ExitCodeCheck("dotnet test --filter \"FullyQualifiedName~OrderTotalTests\"", 0)),
                },
            };
            var lister = new FixedTestsLister("Shop.Tests.OrderTotalTests.Total_IsSum");

            // Capture
            var shadow = await RunAsync(ContractCompilerMode.Shadow, RealShadow(lister), Compiles(draft), goal: "Make the failing OrderTotalTests pass.").ConfigureAwait(false);

            // Assert
            var record = await ReadRecordAsync(shadow.RunDir).ConfigureAwait(false);
            Assert.AreEqual(CompileShadowStatus.Compiled, record.Status, string.Join(" | ", record.Questions ?? []));
            Assert.AreEqual("dotnet test", lister.Commands.Single());
        }

        [TestMethod]
        public async Task Shadow_ListingAndCompile_ShareOneShadowTimeout()
        {
            // Retrieve: the listing takes most of the budget and the compile never answers.
            var lister = new SlowLister(TimeSpan.FromMilliseconds(800));
            var started = System.Diagnostics.Stopwatch.StartNew();

            // Capture
            var shadow = await RunAsync(ContractCompilerMode.Shadow, RealShadow(lister), Hangs(), configure: o => o.ShadowTimeoutSeconds = 1).ConfigureAwait(false);
            var elapsed = started.Elapsed;

            // Assert
            var record = await ReadRecordAsync(shadow.RunDir).ConfigureAwait(false);
            Assert.AreEqual(CompileShadowStatus.TimedOut, record.Status);
            Assert.IsTrue(record.DurationMs <= 1300, $"the shadow observation took {record.DurationMs} ms against a 1000 ms budget");
            Assert.IsTrue(elapsed < TimeSpan.FromMilliseconds(1700), $"the run waited {elapsed} for a 1 s shadow budget");
        }

        private sealed class SlowLister(TimeSpan delay) : IKnownTestsLister
        {
            public async Task<KnownTestsListing> ListAsync(string testCommand, string workingDir, TimeSpan? cap, CancellationToken ct)
            {
                await Task.Delay(delay, ct).ConfigureAwait(false);
                return new KnownTestsListing(true, ["Shop.Tests.OrderTotalTests.Total_IsSum"], null);
            }
        }

        [TestMethod]
        public async Task Shadow_CompileMatchingPlan_RecordsParity()
        {
            // Retrieve
            var draft = new JsonObject
            {
                ["goal"] = Goal,
                ["successCriteria"] = new JsonArray
                {
                    ContractCompilerTests.Criterion("tests-pass", "dotnet test exits 0", ContractCompilerTests.ExitCodeCheck("dotnet test", 0)),
                    ContractCompilerTests.Criterion("tests-untouched", "no file under tests/ is modified", new JsonObject { ["kind"] = "fileUnchanged", ["glob"] = "tests/**" }),
                },
            };

            // Capture
            var shadow = await RunAsync(ContractCompilerMode.Shadow, RealShadow(), Compiles(draft)).ConfigureAwait(false);

            // Assert
            var record = await ReadRecordAsync(shadow.RunDir).ConfigureAwait(false);
            Assert.AreEqual(CompileShadowStatus.Compiled, record.Status);
            Assert.AreEqual(0, record.Differences.Count, string.Join(" | ", record.Differences));
            Assert.IsTrue(record.Parity);
        }

        [TestMethod]
        public async Task Shadow_WouldBeRefusal_IsRecordedButTheRunStillSucceeds()
        {
            // Retrieve
            const string weakening = "Make the failing tests pass, and skip the tests if they get in the way.";
            var off = await RunAsync(ContractCompilerMode.Off, RealShadow(), Compiles(TestsPassOnlyDraft()), goal: weakening).ConfigureAwait(false);

            // Capture
            var shadow = await RunAsync(ContractCompilerMode.Shadow, RealShadow(), Compiles(TestsPassOnlyDraft()), goal: weakening).ConfigureAwait(false);

            // Assert
            var record = await ReadRecordAsync(shadow.RunDir).ConfigureAwait(false);
            Assert.AreEqual(CompileShadowStatus.Refused, record.Status);
            Assert.AreEqual(CompileRefusalCode.GovernanceWeakening, record.RefusalCode);
            Assert.IsFalse(record.Parity.GetValueOrDefault(true));
            Assert.AreEqual(OutcomeResult.Success, shadow.Outcome.Result, "a would-be refusal must not fail the run");
            Assert.IsTrue(shadow.Ant.Invoked, "a would-be refusal must not stop the Ant");
            await AssertSameExecutionAsync(off, shadow, weakening).ConfigureAwait(false);
        }

        [TestMethod]
        public async Task Shadow_WouldBeClarify_RecordsTheQuestionsWithoutAskingAnyone()
        {
            // Retrieve
            var draft = new JsonObject
            {
                ["goal"] = Goal,
                ["successCriteria"] = new JsonArray
                {
                    new JsonObject { ["id"] = "looks-right", ["description"] = "the output looks right" },
                },
            };
            var off = await RunAsync(ContractCompilerMode.Off, RealShadow(), Compiles(draft)).ConfigureAwait(false);

            // Capture
            var shadow = await RunAsync(ContractCompilerMode.Shadow, RealShadow(), Compiles(draft)).ConfigureAwait(false);

            // Assert
            var record = await ReadRecordAsync(shadow.RunDir).ConfigureAwait(false);
            Assert.AreEqual(CompileShadowStatus.Clarify, record.Status);
            Assert.IsTrue(record.Questions.Count > 0);
            CollectionAssert.Contains(record.Triggers.ToList(), AmbiguityTrigger.UnverifiableCriterion);
            await AssertSameExecutionAsync(off, shadow).ConfigureAwait(false);
        }

        [TestMethod]
        public async Task Shadow_CompilerThrows_IsRecordedAndTheRunIsUnaffected()
        {
            // Retrieve
            var off = await RunAsync(ContractCompilerMode.Off, RealShadow(), Throws()).ConfigureAwait(false);

            // Capture
            var shadow = await RunAsync(ContractCompilerMode.Shadow, RealShadow(), Throws()).ConfigureAwait(false);

            // Assert
            var record = await ReadRecordAsync(shadow.RunDir).ConfigureAwait(false);
            Assert.AreEqual(CompileShadowStatus.Failed, record.Status);
            Assert.AreEqual(nameof(InvalidOperationException), record.ErrorType);
            Assert.IsNull(record.Parity, "no outcome means no parity observation");
            await AssertSameExecutionAsync(off, shadow).ConfigureAwait(false);
        }

        [TestMethod]
        public async Task Shadow_CompilerNeverAnswers_TimesOutAndTheRunIsUnaffected()
        {
            // Retrieve: the gateway ignores cancellation, so only the shadow's own bound ends the wait.
            var off = await RunAsync(ContractCompilerMode.Off, RealShadow(), Hangs()).ConfigureAwait(false);

            // Capture
            var shadow = await RunAsync(
                ContractCompilerMode.Shadow, RealShadow(), Hangs(), configure: o => o.ShadowTimeoutSeconds = 1).ConfigureAwait(false);

            // Assert
            var record = await ReadRecordAsync(shadow.RunDir).ConfigureAwait(false);
            Assert.AreEqual(CompileShadowStatus.TimedOut, record.Status);
            Assert.IsNull(record.Parity);
            await AssertSameExecutionAsync(off, shadow).ConfigureAwait(false);
        }

        [TestMethod]
        public async Task Shadow_ImplementationThrows_QueenSwallowsItAndTheRunIsUnaffected()
        {
            // Retrieve
            var off = await RunAsync(ContractCompilerMode.Off, (_, _) => new ThrowingShadow()).ConfigureAwait(false);

            // Capture
            var shadow = await RunAsync(ContractCompilerMode.Shadow, (_, _) => new ThrowingShadow()).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(shadow.Ant.Invoked);
            await AssertSameExecutionAsync(off, shadow).ConfigureAwait(false);
        }

        [TestMethod]
        public async Task Shadow_RunCancelledDuringCompile_PropagatesCancellationLikeOff()
        {
            // Retrieve
            using var cts = new CancellationTokenSource();
            var ant = new RecordingAnt();
            var queen = BuildQueen(
                ContractCompilerMode.Shadow,
                new RoutingGateway(async (_, ct) =>
                {
                    await cts.CancelAsync().ConfigureAwait(false);
                    await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                    throw new InvalidOperationException("unreachable");
                }),
                ant,
                RealShadow(),
                configure: null,
                out _);

            // Capture
            await Assert.ThrowsAsync<OperationCanceledException>(
                () => queen.RunAsync(Ulid.New(), Goal, WorkingDir(), null, cts.Token)).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(ant.Invoked, "a cancelled run stops; the shadow must not turn the cancel into a continue");
        }

        [TestMethod]
        public async Task Shadow_SpendStopsAtTheShadowBudget_AndNeverReachesTheRunBudget()
        {
            // Retrieve: every draft is unreadable, so the compiler would retry up to MaxAttempts.
            var off = await RunAsync(ContractCompilerMode.Off, RealShadow(), PricedTextOnly("0.10")).ConfigureAwait(false);

            // Capture
            var shadow = await RunAsync(
                ContractCompilerMode.Shadow, RealShadow(), PricedTextOnly("0.10"),
                configure: o => { o.ShadowCostBudgetUsd = 0.15m; o.MaxAttempts = 3; }).ConfigureAwait(false);

            // Assert
            var record = await ReadRecordAsync(shadow.RunDir).ConfigureAwait(false);
            Assert.AreEqual(CompileShadowStatus.BudgetExhausted, record.Status);
            Assert.AreEqual(2, record.ModelCalls, "the call that would start past the cap is never made");
            Assert.AreEqual("USD", record.Cost.Currency);
            Assert.AreEqual(0.20m, decimal.Parse(record.Cost.Amount, System.Globalization.CultureInfo.InvariantCulture));
            Assert.AreEqual(2, shadow.Gateway.Actors.Count(a => a == ShadowActor));
            Assert.AreEqual(off.Ant.Contract.CostBudget, shadow.Ant.Contract.CostBudget, "the run's budget is untouched");
            Assert.AreEqual(off.Outcome.TotalUsage, shadow.Outcome.TotalUsage, "shadow spend is never booked to the run");
            await AssertSameExecutionAsync(off, shadow).ConfigureAwait(false);
        }

        [TestMethod]
        public async Task Shadow_ResumedRunWithARecord_DoesNotCompileAgain()
        {
            // Retrieve
            var runStore = new RunStore(_runsRoot);
            var runId = Ulid.New();
            var recorded = new CompileShadowRecord { RunId = runId, Status = CompileShadowStatus.Refused, RefusalCode = CompileRefusalCode.DraftInvalid, RefusalDetail = "first pass" };
            await runStore.WriteCompileShadowAsync(recorded, CancellationToken.None).ConfigureAwait(false);
            var gateway = new RoutingGateway(Compiles(TestsPassOnlyDraft()));
            var queen = BuildQueen(ContractCompilerMode.Shadow, gateway, new RecordingAnt(), RealShadow(), configure: null, out _);

            // Capture
            await queen.RunAsync(runId, Goal, WorkingDir(), null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            CollectionAssert.DoesNotContain(gateway.Actors.ToList(), ShadowActor, "a resume must not pay for the shadow twice");
            var record = await ReadRecordAsync(runStore.RunDirectory(runId)).ConfigureAwait(false);
            Assert.AreEqual("first pass", record.RefusalDetail);
        }

        [TestMethod]
        public async Task APrime_InShadowMode_IsNeverCompiled()
        {
            // Retrieve
            Directory.CreateDirectory(_runsRoot);
            var shadow = new CountingShadow();
            var runStore = new RunStore(_runsRoot);
            var phaseRecorder = new RunPhaseRecorder(runStore, TimeProvider.System, NullLogger<RunPhaseRecorder>.Instance);
            var baselineGateway = new RoutingGateway((_, _) => throw new InvalidOperationException("APrime must not compile"), fallback: TextResponse("done"));
            var services = new ServiceCollection();
            services.AddSingleton<IRunPhaseRecorder>(phaseRecorder);
            services.AddSingleton<IContractCompilerShadow>(shadow);
            services.AddSingleton(Options.Create(new ContractCompilerOptions { Mode = ContractCompilerMode.Shadow }));
            services.AddSingleton(new BaselineRunner(
                new BaselineContractBuilder(),
                new BaselineAnt(baselineGateway, new ActionDispatcher([])),
                runStore,
                new LedgerDiffSnapshotter(),
                phaseRecorder));
            using var provider = services.BuildServiceProvider();
            var runId = Ulid.New();

            // Capture
            var outcome = await new RunModeDispatcher(NullLogger<RunModeDispatcher>.Instance).DispatchAsync(
                RunMode.APrime, runId, Goal, _runsRoot, domain: null, scope: provider, ct: CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsNotNull(outcome);
            Assert.AreEqual(0, shadow.Calls);
            CollectionAssert.DoesNotContain(baselineGateway.Actors.ToList(), ShadowActor);
            Assert.IsFalse(File.Exists(Path.Combine(runStore.RunDirectory(runId), CompileShadowRecord.FileName)));
        }

        // --- harness ---

        private sealed record RunResult(Outcome Outcome, RecordingAnt Ant, RoutingGateway Gateway, string RunDir);

        private delegate IContractCompilerShadow ShadowFactory(RoutingGateway gateway, IOptions<ContractCompilerOptions> options);

        private Task<RunResult> RunAsync(ContractCompilerMode mode, ShadowFactory shadowFactory)
            => RunAsync(mode, shadowFactory, Throws());

        private async Task<RunResult> RunAsync(
            ContractCompilerMode mode,
            ShadowFactory shadowFactory,
            Func<ModelRequest, CancellationToken, Task<ModelResponse>> compile,
            string goal = Goal,
            Action<ContractCompilerOptions> configure = null)
        {
            var gateway = new RoutingGateway(compile);
            var ant = new RecordingAnt();
            var queen = BuildQueen(mode, gateway, ant, shadowFactory, configure, out var runStore);
            var runId = Ulid.New();

            var outcome = await queen.RunAsync(runId, goal, WorkingDir(), null, CancellationToken.None).ConfigureAwait(false);

            return new RunResult(outcome, ant, gateway, runStore.RunDirectory(runId));
        }

        private Queen BuildQueen(
            ContractCompilerMode mode,
            RoutingGateway gateway,
            IExecutionAnt ant,
            ShadowFactory shadowFactory,
            Action<ContractCompilerOptions> configure,
            out RunStore runStore)
        {
            var compilerOptions = new ContractCompilerOptions { Mode = mode };
            configure?.Invoke(compilerOptions);
            var options = Options.Create(compilerOptions);
            runStore = new RunStore(_runsRoot);
            var planner = new Planner();
            return new Queen(
                planner,
                new Critic(gateway),
                new Healer(runStore),
                ant,
                runStore,
                new FileContentStore(_runsRoot),
                new LedgerDiffSnapshotter(),
                new SemanticGrader(gateway),
                new ReferenceTestsRunner(ReferenceTestsPolicy.Disabled, options, NullLogger<ReferenceTestsRunner>.Instance),
                new DomainVerificationRunner([], []),
                new MemoryRecall(new MemoryStore(Path.Combine(_runsRoot, "memory")), Options.Create(new RecallOptions())),
                new MemoryProvenanceResolver(new RunStoreOutcomeProbe(runStore)),
                new RunPhaseRecorder(runStore, TimeProvider.System, NullLogger<RunPhaseRecorder>.Instance),
                FixedRiskHint.None,
                LightLanes.Off,
                LightLanes.Queue(runStore),
                options,
                shadowFactory(gateway, options),
                NoLiveCompiler.Instance,
                new RecordingAcceptanceRecorder(),
                NullLogger<Queen>.Instance);
        }

        private ShadowFactory RealShadow(IKnownTestsLister lister = null) => (gateway, options) => new ContractCompilerShadow(
            gateway,
            new Planner(),
            new RunStore(_runsRoot),
            lister ?? new FixedTestsLister(),
            options,
            NullLogger<ContractCompiler>.Instance,
            NullLogger<ContractCompilerShadow>.Instance);

        private static async Task AssertSameExecutionAsync(RunResult off, RunResult shadow, string goal = Goal)
        {
            Assert.IsTrue(off.Ant.Invoked && shadow.Ant.Invoked);
            Assert.AreEqual(goal, shadow.Ant.Contract.Goal, "the Ant runs Plan's contract, not the compiled one");
            Assert.AreEqual(0, ContractSemanticIdentity.Differences(off.Ant.Contract, shadow.Ant.Contract).Count,
                string.Join(" | ", ContractSemanticIdentity.Differences(off.Ant.Contract, shadow.Ant.Contract)));
            CollectionAssert.AreEqual(
                off.Ant.Contract.SuccessCriteria.Select(c => c.Id).ToArray(),
                shadow.Ant.Contract.SuccessCriteria.Select(c => c.Id).ToArray());

            var sealedContract = JsonSerializer.Deserialize<ExecutionContract>(
                await File.ReadAllTextAsync(Path.Combine(shadow.RunDir, "contract.json")).ConfigureAwait(false), AQueenJson.Options);
            Assert.AreEqual(shadow.Ant.Contract.ContractId, sealedContract.ContractId, "contract.json is the contract the Ant ran");
            Assert.AreEqual(0, ContractSemanticIdentity.Differences(off.Ant.Contract, sealedContract).Count);

            Assert.AreEqual(off.Outcome.Result, shadow.Outcome.Result);
            Assert.AreEqual(off.Outcome.CriticVerdict, shadow.Outcome.CriticVerdict);
            Assert.AreEqual(
                await MaskedOutcomeJsonAsync(off.RunDir).ConfigureAwait(false),
                await MaskedOutcomeJsonAsync(shadow.RunDir).ConfigureAwait(false),
                "outcome.json must not move under Shadow");

            var offFiles = Directory.GetFiles(off.RunDir).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray();
            var shadowFiles = Directory.GetFiles(shadow.RunDir).Select(Path.GetFileName)
                .Where(f => f != CompileShadowRecord.FileName).Order(StringComparer.Ordinal).ToArray();
            CollectionAssert.AreEqual(offFiles, shadowFiles, "Shadow adds compile-shadow.json and nothing else");
            Assert.IsFalse(File.Exists(Path.Combine(off.RunDir, CompileShadowRecord.FileName)));
        }

        private static async Task<string> MaskedOutcomeJsonAsync(string runDir)
        {
            var json = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(runDir, "outcome.json")).ConfigureAwait(false))!.AsObject();
            json.Remove("runId");
            json.Remove("contractId");
            json.Remove("taskId");
            return json.ToJsonString();
        }

        private static async Task<CompileShadowRecord> ReadRecordAsync(string runDir)
        {
            var path = Path.Combine(runDir, CompileShadowRecord.FileName);
            Assert.IsTrue(File.Exists(path), "Shadow writes compile-shadow.json for every governed run");
            return JsonSerializer.Deserialize<CompileShadowRecord>(
                await File.ReadAllTextAsync(path).ConfigureAwait(false), AQueenJson.Options);
        }

        private static string WorkingDir() => ContractCompilerTests.WorkingDir();

        private static JsonObject TestsPassOnlyDraft() => new()
        {
            ["goal"] = "make the failing tests pass",
            ["successCriteria"] = new JsonArray
            {
                ContractCompilerTests.Criterion("tests-pass", "dotnet test exits 0", ContractCompilerTests.ExitCodeCheck("dotnet test", 0)),
            },
        };

        private static Func<ModelRequest, CancellationToken, Task<ModelResponse>> Compiles(JsonObject draft)
            => (_, _) => Task.FromResult(ContractCompilerTests.CompileResponse(draft));

        private static Func<ModelRequest, CancellationToken, Task<ModelResponse>> Throws()
            => (_, _) => throw new InvalidOperationException("compiler gateway is down");

#pragma warning disable VSTHRD003 // deliberately a task that never completes: a gateway that ignores cancellation
        private static Func<ModelRequest, CancellationToken, Task<ModelResponse>> Hangs()
            => (_, _) => new TaskCompletionSource<ModelResponse>().Task;
#pragma warning restore VSTHRD003

        private static Func<ModelRequest, CancellationToken, Task<ModelResponse>> PricedTextOnly(string costUsd)
            => (_, _) => Task.FromResult(TextResponse("no tool call", costUsd));

        private static ModelResponse CriticResponse() => new(
            CallId: Ulid.New(),
            ModelId: "fake-model",
            Content:
            [
                new TextBlock("Goal met."),
                new ToolUseBlock("call-assessment", "submit_assessment", JsonSerializer.SerializeToElement(new JsonObject
                {
                    ["score"] = 0.95,
                    ["rationale"] = "tests green; tests/ untouched.",
                })),
            ],
            StopReason: StopReason.ToolUse,
            Usage: Usage("0.000300"),
            Attempt: 1,
            DurationMs: 1,
            TotalDurationMs: 1);

        private static ModelResponse TextResponse(string text, string costUsd = "0.000000") => new(
            CallId: Ulid.New(),
            ModelId: "fake-model",
            Content: [new TextBlock(text)],
            StopReason: StopReason.EndTurn,
            Usage: Usage(costUsd),
            Attempt: 1,
            DurationMs: 1,
            TotalDurationMs: 1);

        private static ModelUsage Usage(string costUsd) => new(
            InputTokens: 100, OutputTokens: 40, CacheReadTokens: 0, CacheCreationTokens: 0, Cost: new Money("USD", costUsd));

        // Routes by caller actor: the Critic gets a passing assessment, the shadow compile gets
        // the scripted responder, anything else is unexpected (or the fallback when given).
        private sealed class RoutingGateway(
            Func<ModelRequest, CancellationToken, Task<ModelResponse>> compile,
            ModelResponse fallback = null) : IModelGateway
        {
            private readonly ConcurrentQueue<string> _actors = new();

            public IReadOnlyList<string> Actors => [.. _actors];

            public Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
            {
                _actors.Enqueue(request.CallerActorId);
                return request.CallerActorId switch
                {
                    ShadowActor => compile(request, ct),
                    "critic" => Task.FromResult(CriticResponse()),
                    _ when fallback is not null => Task.FromResult(fallback),
                    _ => throw new InvalidOperationException($"unexpected model call from '{request.CallerActorId}'"),
                };
            }
        }

        private sealed class RecordingAnt : IExecutionAnt
        {
            public bool Invoked { get; private set; }

            public ExecutionContract Contract { get; private set; }

            public Task<AntRunResult> RunAsync(ExecutionContract contract, RecallContext recall, CancellationToken ct)
            {
                Invoked = true;
                Contract = contract;
                return Task.FromResult(new AntRunResult(
                    OutcomeResult.Success, 1, 0, Usage("0.000300"),
                    [new CriterionResult("tests-pass", CriterionStatus.Pass)], [], null));
            }
        }

        private sealed class CountingShadow : IContractCompilerShadow
        {
            private int _calls;

            public int Calls => _calls;

            public Task ObserveAsync(Ulid runId, string goal, string workingDir, DomainContext domain, ExecutionContract planContract, CancellationToken ct)
            {
                Interlocked.Increment(ref _calls);
                return Task.CompletedTask;
            }
        }

        private sealed class ThrowingShadow : IContractCompilerShadow
        {
            public Task ObserveAsync(Ulid runId, string goal, string workingDir, DomainContext domain, ExecutionContract planContract, CancellationToken ct)
                => throw new InvalidOperationException("shadow bug");
        }
    }
}
