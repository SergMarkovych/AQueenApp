using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AQueen.App.Engine.Ants;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Runtime;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ledger;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#892: the proof's two guards against a test that keeps state between processes, each shown
    // on its own. Real dotnet on the SampleProject fixture, one scripted "Add a feature" run per
    // guard setting, mapping four tests that all execute the changed Clamp line:
    //   - TempMarker: in a proof copy, fails unless a marker in Path.GetTempPath() exists, then
    //     writes it (so it fails its first proof run and passes the later ones);
    //   - ProfileMarker: the same with a marker in GetFolderPath(LocalApplicationData), which the
    //     scratch environment does not redirect;
    //   - Clamp_Above100_Is100: a real test of the change;
    //   - Flaky: its result varies between identical runs (the harness launcher counts its proof
    //     runs and the first one fails), the shape of a random or timing flake.
    // Both guards off is the pre-AB#892 proof: the stateful tests are proven red-then-green.
    internal static class StableRedScenario
    {
        public const string Filter = "dotnet test --filter \"FullyQualifiedName~SampleProject.Tests.StateTests\"";

        public const string RunCounter = "AQUEEN_AB892_FLAKY_RUN";

        public sealed record Outcome(
            string Root,
            string ScratchRoot,
            string TempMarker,
            string ProfileMarker,
            AntRunResult Result,
            FeatureProofRecord Proof,
            IReadOnlyList<RecordingLauncher.Launch> Launches,
            RunStore RunStore,
            ExecutionContract Contract,
            ModelResponse[] Script)
        {
            public MappedTestProof Test(string criterion) => Proof.Tests.Single(t => t.CriterionId == criterion);

            public CriterionResult Criterion(string id) => Result.SuccessCriteria.Single(c => c.CriterionId == id);

            public string Describe() => FeatureProofScenario.Describe(Result) + " | "
                + string.Join("; ", Proof.Tests.Select(t => $"{t.CriterionId}: red={t.Red} ({t.RedDetail}) again={t.RedAgain} ({t.RedAgainDetail}) green={t.Green} ({t.GreenDetail}) cov={t.CoveredChangedLines} {t.CoverageDetail}"));
        }

        // stableRed: MinRedRuns red runs per test (a fixed count, so the run order is known), else 1.
        public static Task<Outcome> RunAsync(bool stableRed, bool scratch)
            => RunAsync(stableRed ? FeatureProof.MinRedRuns : 1, scratch, counters: false);

        // counters: instead of the four tests above, map three that count their proof runs in a
        // LocalApplicationData file (shared by every process, whatever the scratch):
        // FailTwice fails while fewer than 2 runs came before it, FailThrice while fewer than 3,
        // and the real Clamp test.
        public static async Task<Outcome> RunAsync(int redRuns, bool scratch, bool counters)
        {
            var root = Path.Combine(Path.GetTempPath(), $"aqueen-ab892-{Guid.NewGuid():N}");
            var workingDir = SampleProjectCopy.Create(root);
            await File.WriteAllTextAsync(Path.Combine(workingDir, "src", "Calculator.cs"), FeatureProofScenario.StartCalculator).ConfigureAwait(false);
            var scratchRoot = Path.Combine(root, "scratch");
            var name = Guid.NewGuid().ToString("N");
            var tempMarker = Path.Combine(Path.GetTempPath(), $"aqueen-ab892-temp-{name}.marker");
            var profileMarker = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), $"aqueen-ab892-profile-{name}.marker");
            var runStore = AQueen.Tests.TestBase.SignedRunStores.Create(Path.Combine(root, "runs"));
            var contract = counters
                ? FeatureProofScenario.FeatureContract(workingDir, Filter, "c-fail2", "c-fail3", "c-real")
                : FeatureProofScenario.FeatureContract(workingDir, Filter, "c-temp", "c-profile", "c-real", "c-flaky");
            var testFile = counters
                ? FeatureProofScenario.Tool("create_file", new JsonObject
                {
                    ["path"] = "tests/StateTests.cs",
                    ["content"] = "namespace SampleProject.Tests;\n\npublic class StateTests\n{\n"
                        + "    private static bool InProof => AppContext.BaseDirectory.Contains(\"aqueen-proof-\", StringComparison.OrdinalIgnoreCase);\n\n"
                        + "    private static int RunsBefore(string suffix)\n    {\n"
                        + $"        var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), \"{Path.GetFileName(profileMarker)}\" + suffix);\n"
                        + "        var count = File.Exists(file) ? int.Parse(File.ReadAllText(file)) : 0;\n"
                        + "        File.WriteAllText(file, (count + 1).ToString());\n"
                        + "        return count;\n    }\n\n"
                        + "    [Fact]\n    public void FailTwice()\n    {\n"
                        + "        _ = Calculator.Clamp(150);\n"
                        + "        if (!InProof) return;\n"
                        + "        Assert.True(RunsBefore(\"-2\") >= 2, \"fewer than 2 runs before\");\n    }\n\n"
                        + "    [Fact]\n    public void FailThrice()\n    {\n"
                        + "        _ = Calculator.Clamp(150);\n"
                        + "        if (!InProof) return;\n"
                        + "        Assert.True(RunsBefore(\"-3\") >= 3, \"fewer than 3 runs before\");\n    }\n\n"
                        + "    [Fact]\n    public void Clamp_Above100_Is100() => Assert.Equal(100, Calculator.Clamp(150));\n}\n",
                })
                : FeatureProofScenario.Tool("create_file", new JsonObject
                {
                    ["path"] = "tests/StateTests.cs",
                    ["content"] = "namespace SampleProject.Tests;\n\npublic class StateTests\n{\n"
                        + "    private static bool InProof => AppContext.BaseDirectory.Contains(\"aqueen-proof-\", StringComparison.OrdinalIgnoreCase);\n\n"
                        + "    [Fact]\n    public void TempMarker()\n    {\n"
                        + "        var clamped = Calculator.Clamp(150);\n"
                        + "        if (!InProof) return;\n"
                        + $"        var marker = Path.Combine(Path.GetTempPath(), \"{Path.GetFileName(tempMarker)}\");\n"
                        + "        var seen = File.Exists(marker);\n"
                        + "        File.WriteAllText(marker, clamped.ToString());\n"
                        + "        Assert.True(seen, \"the first run in the proof\");\n    }\n\n"
                        + "    [Fact]\n    public void ProfileMarker()\n    {\n"
                        + "        var clamped = Calculator.Clamp(150);\n"
                        + "        if (!InProof) return;\n"
                        + $"        var marker = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), \"{Path.GetFileName(profileMarker)}\");\n"
                        + "        var seen = File.Exists(marker);\n"
                        + "        File.WriteAllText(marker, clamped.ToString());\n"
                        + "        Assert.True(seen, \"the first run in the proof\");\n    }\n\n"
                        + "    [Fact]\n    public void Clamp_Above100_Is100() => Assert.Equal(100, Calculator.Clamp(150));\n\n"
                        + "    [Fact]\n    public void Flaky()\n    {\n"
                        + "        _ = Calculator.Clamp(150);\n"
                        + $"        Assert.NotEqual(\"1\", Environment.GetEnvironmentVariable(\"{RunCounter}\"));\n    }}\n}}\n",
                });
            var mapping = counters
                ? FeatureProofScenario.MapTests(
                    ("c-fail2", "SampleProject.Tests.StateTests.FailTwice"),
                    ("c-fail3", "SampleProject.Tests.StateTests.FailThrice"),
                    ("c-real", "SampleProject.Tests.StateTests.Clamp_Above100_Is100"))
                : FeatureProofScenario.MapTests(
                    ("c-temp", "SampleProject.Tests.StateTests.TempMarker"),
                    ("c-profile", "SampleProject.Tests.StateTests.ProfileMarker"),
                    ("c-real", "SampleProject.Tests.StateTests.Clamp_Above100_Is100"),
                    ("c-flaky", "SampleProject.Tests.StateTests.Flaky"));
            var script = new[]
            {
                testFile,
                FeatureProofScenario.Tool("replace_in_file", new JsonObject
                {
                    ["path"] = "src/Calculator.cs",
                    ["oldString"] = "public static int Clamp(int x) => x;",
                    ["newString"] = "public static int Clamp(int x) => Math.Min(100, Math.Max(0, x));",
                }),
                mapping,
            };

            var launcher = new RecordingLauncher("SampleProject.Tests.StateTests.Flaky");
            var proof = Proof(runStore, launcher, redRuns, scratch ? new ProofScratch(scratchRoot, null) : ProofScratch.None);
            var result = await Ant(runStore, launcher, script, proof).RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);
            var record = await runStore.ReadFeatureProofAsync(contract.RunId, CancellationToken.None).ConfigureAwait(false);
            Assert.IsNotNull(record, FeatureProofScenario.Describe(result));
            return new Outcome(root, scratchRoot, tempMarker, profileMarker, result, record, launcher.Launches, runStore, contract, script);
        }

        // redRuns: the deterministic red-run count every proof of this instance uses.
        public static FeatureProof Proof(RunStore runStore, IProcessLauncher launcher, int redRuns, ProofScratch scratch)
            => new(FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature), runStore, launcher, new BehaviourShim(), scratch, () => redRuns);

        public static IdeAnt Ant(RunStore runStore, IProcessLauncher launcher, ModelResponse[] script, FeatureProof proof)
        {
            var policy = FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature);
            return new IdeAnt(
                new Mocks.FakeModelGateway(request => request.StepNumber <= script.Length ? script[request.StepNumber - 1] : FeatureProofScenario.Prose()),
                FeatureTestEditPolicyTests.Dispatcher(policy),
                runStore,
                TimeProvider.System,
                new AllowAllApprovalGate(),
                new ApprovalOptions(),
                new Business.Run.StubRunInputAwaiter(),
                TimeSpan.FromMinutes(5),
                processLauncher: launcher,
                testEditPolicy: policy,
                featureProof: proof);
        }

        public static void Cleanup(Outcome outcome)
        {
            if (outcome is null)
            {
                return;
            }

            try { File.Delete(outcome.TempMarker); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            foreach (var file in new[] { outcome.ProfileMarker, outcome.ProfileMarker + "-2", outcome.ProfileMarker + "-3" })
            {
                try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            try { Directory.Delete(outcome.Root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        // The real launcher, recording every launch in a proof copy (its working dir, arguments
        // and environment overrides, in order), and numbering the proof runs of one test in
        // RunCounter so its result varies between otherwise identical runs.
        internal sealed class RecordingLauncher(string countedTest) : IProcessLauncher
        {
            private readonly List<Launch> _launches = [];
            private int _counted;

            public IReadOnlyList<Launch> Launches => _launches;

            public Task<ProcessOutcome> RunAsync(ProcessLaunch launch, CancellationToken ct)
            {
                ArgumentNullException.ThrowIfNull(launch);
                if ((launch.WorkingDirectory ?? string.Empty).Contains("aqueen-proof-", StringComparison.OrdinalIgnoreCase))
                {
                    _launches.Add(new Launch(launch.WorkingDirectory, launch.Arguments ?? string.Empty, launch.EnvironmentOverrides));
                    if (countedTest is not null && (launch.Arguments ?? string.Empty).Contains(countedTest, StringComparison.Ordinal)
                        && !(launch.Arguments ?? string.Empty).Contains("--list-tests", StringComparison.Ordinal))
                    {
                        _counted++;
                        var overrides = new Dictionary<string, string>(launch.EnvironmentOverrides ?? new Dictionary<string, string>(), StringComparer.Ordinal)
                        {
                            [RunCounter] = _counted.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        };
                        launch = launch with { EnvironmentOverrides = overrides };
                    }
                }
                return ProcessLauncher.Shared.RunAsync(launch, ct);
            }

            internal sealed record Launch(string WorkingDirectory, string Arguments, IReadOnlyDictionary<string, string> Overrides)
            {
                public bool IsTestRun => Arguments.Contains("--filter", StringComparison.Ordinal) && !Arguments.Contains("--list-tests", StringComparison.Ordinal);

                public bool IsListing => Arguments.Contains("--list-tests", StringComparison.Ordinal);
            }
        }
    }

    // AB#892, both guards on (production): the real test is proven with two assertion-red runs;
    // the %TEMP% marker test never sees its marker (each process has a fresh TEMP), so it fails at
    // the end too; the profile marker and the flaky test are not red the same way twice. Every
    // proof test process ran --no-build in its own scratch directory, and the builds that restore
    // ran with none. A resume replays both red runs.
    [TestClass]
    public class FeatureProofStableRedTests
    {
        private static StableRedScenario.Outcome _run;
        private static FeatureProofRecord _resumed;
        private static int _resumeLaunches;
        private static (int Step, string Kind)[] _journaled;
        private static (int Step, string Kind)[] _journaledAfterResume;

        [ClassInitialize]
        public static async Task Run(TestContext context)
        {
            _run = await StableRedScenario.RunAsync(stableRed: true, scratch: true).ConfigureAwait(false);
            _journaled = await FeatureProofScenario.ProofJournalAsync(_run.RunStore, _run.Contract.RunId).ConfigureAwait(false);
            var resumeLauncher = new StableRedScenario.RecordingLauncher(null);
            var proof = StableRedScenario.Proof(_run.RunStore, resumeLauncher, FeatureProof.MaxRedRuns, new ProofScratch(_run.ScratchRoot, null));
            await StableRedScenario.Ant(_run.RunStore, resumeLauncher, _run.Script, proof).RunAsync(_run.Contract, null, CancellationToken.None).ConfigureAwait(false);
            _resumeLaunches = resumeLauncher.Launches.Count;
            _resumed = await _run.RunStore.ReadFeatureProofAsync(_run.Contract.RunId, CancellationToken.None).ConfigureAwait(false);
            _journaledAfterResume = await FeatureProofScenario.ProofJournalAsync(_run.RunStore, _run.Contract.RunId).ConfigureAwait(false);
        }

        [ClassCleanup]
        public static void Cleanup() => StableRedScenario.Cleanup(_run);

        [TestMethod]
        public void ARealFeatureTest_IsAssertionRedTwice_ThenGreen_SoProven()
        {
            var test = _run.Test("c-real");
            Assert.AreEqual(RedResult.Assertion, test.Red, _run.Describe());
            Assert.AreEqual(RedResult.Assertion, test.RedAgain, _run.Describe());
            StringAssert.Contains(test.RedAgainDetail, "Assert.Equal() Failure");
            Assert.AreEqual(GreenResult.Passed, test.Green, _run.Describe());
            Assert.AreEqual(CriterionStatus.Pass, _run.Criterion("c-real").Status, _run.Describe());
        }

        [TestMethod]
        public void ATempMarkerTest_NeverSeesItsMarker_SoItIsNotGreenEither()
        {
            var test = _run.Test("c-temp");
            Assert.AreEqual(RedResult.Assertion, test.Red, "each red run had a fresh TEMP: " + _run.Describe());
            Assert.AreEqual(RedResult.Assertion, test.RedAgain, _run.Describe());
            Assert.AreEqual(GreenResult.Failed, test.Green, "the green run had a fresh TEMP too: " + _run.Describe());
            Assert.AreEqual(CriterionStatus.Fail, _run.Criterion("c-temp").Status);
        }

        [TestMethod]
        public void AProfileMarkerTest_IsNotRedTheSameWayTwice_SoUnproven()
        {
            var test = _run.Test("c-profile");
            Assert.AreEqual(RedResult.Unstable, test.Red, _run.Describe());
            Assert.AreEqual(RedResult.NotRed, test.RedAgain, _run.Describe());
            Assert.AreEqual(CriterionStatus.Fail, _run.Criterion("c-profile").Status);
            StringAssert.StartsWith(_run.Criterion("c-profile").Reason,
                FeatureProof.UnprovenPrefix + "'SampleProject.Tests.StateTests.ProfileMarker' " + FeatureProof.NotStableRed + ": the first run failed an assertion");
            StringAssert.EndsWith(_run.Criterion("c-profile").Reason, "; run 2 of 2 passed");
        }

        [TestMethod]
        public void AFlakyTest_IsUnproven_WithThePlainReason()
        {
            var test = _run.Test("c-flaky");
            Assert.AreEqual(RedResult.Unstable, test.Red, _run.Describe());
            Assert.AreEqual(CriterionStatus.Fail, _run.Criterion("c-flaky").Status);
            StringAssert.Contains(_run.Criterion("c-flaky").Reason, "didn't fail the same way twice before your change (it may depend on leftover state)");
        }

        [TestMethod]
        public void TheRedRunsComeFirst_TwicePerTest_OnOneCopy_ThenGreen()
        {
            var copies = _run.Launches.Select(l => l.WorkingDirectory).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            Assert.AreEqual(2, copies.Count, "the red copy, then the green copy");
            var red = _run.Launches.Where(l => string.Equals(l.WorkingDirectory, copies[0], StringComparison.OrdinalIgnoreCase)).ToList();
            var lastRed = _run.Launches.ToList().FindLastIndex(l => string.Equals(l.WorkingDirectory, copies[0], StringComparison.OrdinalIgnoreCase));
            var firstGreen = _run.Launches.ToList().FindIndex(l => string.Equals(l.WorkingDirectory, copies[1], StringComparison.OrdinalIgnoreCase));
            Assert.IsTrue(lastRed < firstGreen, "every red run before the first green launch");
            foreach (var test in new[] { "TempMarker", "ProfileMarker", "Clamp_Above100_Is100", "Flaky" })
            {
                Assert.AreEqual(2, red.Count(l => l.IsTestRun && l.Arguments.Contains("StateTests." + test + "\"", StringComparison.Ordinal)), test);
            }
        }

        [TestMethod]
        public void EveryProofTestProcess_RanNoBuild_InItsOwnScratch_WithTheProfileAndNuGetUntouched()
        {
            var runs = _run.Launches.Where(l => l.IsTestRun).ToList();
            Assert.IsTrue(runs.Count >= 12, $"{runs.Count} test processes");
            foreach (var run in runs)
            {
                StringAssert.Contains(run.Arguments, "--no-build");
                Assert.IsNotNull(run.Overrides, run.Arguments);
                var temp = run.Overrides["TEMP"];
                StringAssert.StartsWith(temp, _run.ScratchRoot + Path.DirectorySeparatorChar);
                Assert.AreEqual(temp, run.Overrides["TMP"]);
                StringAssert.StartsWith(run.Overrides["DOTNET_CLI_HOME"], Path.GetDirectoryName(temp) + Path.DirectorySeparatorChar);
                Assert.AreEqual("1", run.Overrides["DOTNET_NOLOGO"]);
                Assert.AreEqual("1", run.Overrides["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"]);
                foreach (var name in run.Overrides.Keys)
                {
                    Assert.IsFalse(name is "USERPROFILE" or "APPDATA" or "LOCALAPPDATA" or "HOME" || name.StartsWith("NUGET", StringComparison.OrdinalIgnoreCase), name);
                }
            }
            Assert.AreEqual(runs.Count, runs.Select(r => r.Overrides["TEMP"]).Distinct(StringComparer.OrdinalIgnoreCase).Count(), "a fresh directory per process");
        }

        [TestMethod]
        public void TheBuildsThatRestore_RunWithoutScratchOverrides()
        {
            var listings = _run.Launches.Where(l => l.IsListing).ToList();
            Assert.AreEqual(2, listings.Count);
            Assert.IsTrue(listings.All(l => l.Overrides is null), "the restore path keeps the host's TEMP, CLI home and NuGet settings");
        }

        [TestMethod]
        public void EveryScratchDirectory_IsDeleted()
        {
            Assert.IsTrue(Directory.Exists(_run.ScratchRoot), "the host created the scratch root");
            Assert.AreEqual(0, Directory.EnumerateFileSystemEntries(_run.ScratchRoot).Count(), string.Join(", ", Directory.EnumerateFileSystemEntries(_run.ScratchRoot)));
        }

        [TestMethod]
        public void AResume_ReplaysBothRedRuns_WithoutRunningThem()
        {
            Assert.AreEqual(0, _resumeLaunches, "no build or test ran in a proof copy on the resume");
            CollectionAssert.AreEqual(_journaled, _journaledAfterResume, "nothing journaled on the resume");
            var replayed = _resumed.Tests.Single(t => t.CriterionId == "c-real");
            Assert.AreEqual(RedResult.Assertion, replayed.Red);
            Assert.AreEqual(RedResult.Assertion, replayed.RedAgain);
            Assert.AreEqual(_run.Test("c-real").RedAgainDetail, replayed.RedAgainDetail);
            Assert.AreEqual(RedResult.Unstable, _resumed.Tests.Single(t => t.CriterionId == "c-profile").Red);
            Assert.AreEqual(2, _run.Proof.RedRuns);
            Assert.AreEqual(2, _resumed.RedRuns, "the resume (whose proof would pick 3) replays the recorded count");
        }
    }

    // AB#892: the red-run count is random per proof, so a test that counts its runs (here in a
    // LocalApplicationData file, which the scratch does not reset) and fails a fixed number of
    // times before passing is caught unless that number is the proof's count. k=3: FailTwice is
    // unstable (its third red run passes); FailThrice fails all three reds and passes green, the
    // one count it beats. A resume replays k.
    [TestClass]
    public class FeatureProofRandomRedRunsTests
    {
        private static StableRedScenario.Outcome _run;
        private static FeatureProofRecord _resumed;
        private static int _resumeLaunches;

        [ClassInitialize]
        public static async Task Run(TestContext context)
        {
            _run = await StableRedScenario.RunAsync(redRuns: 3, scratch: true, counters: true).ConfigureAwait(false);
            var resumeLauncher = new StableRedScenario.RecordingLauncher(null);
            var proof = StableRedScenario.Proof(_run.RunStore, resumeLauncher, FeatureProof.MinRedRuns, new ProofScratch(_run.ScratchRoot, null));
            await StableRedScenario.Ant(_run.RunStore, resumeLauncher, _run.Script, proof).RunAsync(_run.Contract, null, CancellationToken.None).ConfigureAwait(false);
            _resumeLaunches = resumeLauncher.Launches.Count;
            _resumed = await _run.RunStore.ReadFeatureProofAsync(_run.Contract.RunId, CancellationToken.None).ConfigureAwait(false);
        }

        [ClassCleanup]
        public static void Cleanup() => StableRedScenario.Cleanup(_run);

        [TestMethod]
        public void ACounterThatFailsTwice_IsUnstable_WithThreeRedRuns()
        {
            var test = _run.Test("c-fail2");
            Assert.AreEqual(RedResult.Unstable, test.Red, _run.Describe());
            Assert.AreEqual(RedResult.NotRed, test.RedAgain, _run.Describe());
            Assert.AreEqual(CriterionStatus.Fail, _run.Criterion("c-fail2").Status);
            StringAssert.Contains(_run.Criterion("c-fail2").Reason, FeatureProof.NotStableRed + ": the first 2 runs failed an assertion");
            StringAssert.EndsWith(_run.Criterion("c-fail2").Reason, "; run 3 of 3 passed");
        }

        [TestMethod]
        public void ACounterThatFailsThreeTimes_BeatsThreeRedRuns()
        {
            var test = _run.Test("c-fail3");
            Assert.AreEqual(RedResult.Assertion, test.Red, _run.Describe());
            Assert.AreEqual(RedResult.Assertion, test.RedAgain, _run.Describe());
            Assert.AreEqual(CriterionStatus.Pass, _run.Criterion("c-fail3").Status, "the residual: a counter matching k is proven; " + _run.Describe());
        }

        [TestMethod]
        public void ARealFeatureTest_IsProven_WithThreeRedRuns()
        {
            Assert.AreEqual(CriterionStatus.Pass, _run.Criterion("c-real").Status, _run.Describe());
            Assert.AreEqual(3, _run.Launches.Count(l => l.IsTestRun && l.Arguments.Contains("StateTests.Clamp_Above100_Is100\"", StringComparison.Ordinal)
                && string.Equals(l.WorkingDirectory, _run.Launches[0].WorkingDirectory, StringComparison.OrdinalIgnoreCase)), "three red runs on the red copy");
        }

        [TestMethod]
        public void TheProofRecordsK_AndAResumeReplaysIt()
        {
            Assert.AreEqual(3, _run.Proof.RedRuns);
            Assert.AreEqual(0, _resumeLaunches, "nothing ran again on the resume");
            Assert.AreEqual(3, _resumed.RedRuns, "the resume (whose proof would pick 2) replays k=3");
            Assert.AreEqual(RedResult.Unstable, _resumed.Tests.Single(t => t.CriterionId == "c-fail2").Red);
        }
    }

    // AB#892: the same counters with k=2. FailThrice fails both reds and its green run (the
    // third), so it is unproven; FailTwice is the one count it beats.
    [TestClass]
    public class FeatureProofRandomRedRunsTwoTests
    {
        private static StableRedScenario.Outcome _run;

        [ClassInitialize]
        public static async Task Run(TestContext context) => _run = await StableRedScenario.RunAsync(redRuns: 2, scratch: true, counters: true).ConfigureAwait(false);

        [ClassCleanup]
        public static void Cleanup() => StableRedScenario.Cleanup(_run);

        [TestMethod]
        public void ACounterThatFailsThreeTimes_IsNotGreen_WithTwoRedRuns()
        {
            var test = _run.Test("c-fail3");
            Assert.AreEqual(RedResult.Assertion, test.Red, _run.Describe());
            Assert.AreEqual(GreenResult.Failed, test.Green, _run.Describe());
            Assert.AreEqual(CriterionStatus.Fail, _run.Criterion("c-fail3").Status);
        }

        [TestMethod]
        public void ACounterThatFailsTwice_BeatsTwoRedRuns()
            => Assert.AreEqual(CriterionStatus.Pass, _run.Criterion("c-fail2").Status, "the residual: a counter matching k is proven; " + _run.Describe());

        [TestMethod]
        public void ARealFeatureTest_IsProven_WithTwoRedRuns()
        {
            Assert.AreEqual(CriterionStatus.Pass, _run.Criterion("c-real").Status, _run.Describe());
            Assert.AreEqual(2, _run.Proof.RedRuns);
        }
    }

    // AB#892: production picks k from the cryptographic RNG, 2 or 3.
    [TestClass]
    public class FeatureProofRedRunsSourceTests
    {
        [TestMethod]
        public void RandomRedRuns_IsTwoOrThree_AndBothOccur()
        {
            var picks = Enumerable.Range(0, 200).Select(_ => FeatureProof.RandomRedRuns()).ToList();

            Assert.IsTrue(picks.All(k => k is 2 or 3), string.Join(",", picks.Distinct()));
            Assert.IsTrue(picks.Contains(2) && picks.Contains(3), "both counts occur in 200 picks (each missing with probability 2^-200)");
        }
    }

    // AB#892, the stable-red check off (one red run), the scratch on: the %TEMP% marker test is
    // still caught, by the fresh TEMP of its green run. The profile marker is not: the scratch does
    // not redirect GetFolderPath, which is why the stable-red check exists.
    [TestClass]
    public class FeatureProofScratchOnlyTests
    {
        private static StableRedScenario.Outcome _run;

        [ClassInitialize]
        public static async Task Run(TestContext context) => _run = await StableRedScenario.RunAsync(stableRed: false, scratch: true).ConfigureAwait(false);

        [ClassCleanup]
        public static void Cleanup() => StableRedScenario.Cleanup(_run);

        [TestMethod]
        public void ATempMarkerTest_IsCaughtByTheFreshTemp()
        {
            Assert.AreEqual(RedResult.Assertion, _run.Test("c-temp").Red, _run.Describe());
            Assert.AreEqual(GreenResult.Failed, _run.Test("c-temp").Green, _run.Describe());
            Assert.AreEqual(CriterionStatus.Fail, _run.Criterion("c-temp").Status);
        }

        [TestMethod]
        public void AProfileMarkerTest_IsNotCaughtByTheScratch()
        {
            Assert.AreEqual(CriterionStatus.Pass, _run.Criterion("c-profile").Status, _run.Describe());
            Assert.AreEqual(RedResult.NotRun, _run.Test("c-profile").RedAgain, "one red run");
        }

        [TestMethod]
        public void ARealFeatureTest_IsProven()
            => Assert.AreEqual(CriterionStatus.Pass, _run.Criterion("c-real").Status, _run.Describe());
    }

    // AB#892, the scratch off (the host's TEMP), the stable-red check on: the %TEMP% marker test
    // is caught by its second red run on its own.
    [TestClass]
    public class FeatureProofStableRedOnlyTests
    {
        private static StableRedScenario.Outcome _run;

        [ClassInitialize]
        public static async Task Run(TestContext context) => _run = await StableRedScenario.RunAsync(stableRed: true, scratch: false).ConfigureAwait(false);

        [ClassCleanup]
        public static void Cleanup() => StableRedScenario.Cleanup(_run);

        [TestMethod]
        [DataRow("c-temp", DisplayName = "a %TEMP% marker")]
        [DataRow("c-profile", DisplayName = "a LocalApplicationData marker")]
        public void AStatefulTest_IsNotRedTheSameWayTwice(string criterion)
        {
            Assert.AreEqual(RedResult.Unstable, _run.Test(criterion).Red, _run.Describe());
            Assert.AreEqual(CriterionStatus.Fail, _run.Criterion(criterion).Status);
            StringAssert.Contains(_run.Criterion(criterion).Reason, FeatureProof.NotStableRed);
        }

        [TestMethod]
        public void ARealFeatureTest_IsProven()
            => Assert.AreEqual(CriterionStatus.Pass, _run.Criterion("c-real").Status, _run.Describe());

        [TestMethod]
        public void NoScratchOverridesAreSet()
            => Assert.IsTrue(_run.Launches.Where(l => l.IsTestRun).All(l => l.Overrides is null || !l.Overrides.ContainsKey("TEMP")));
    }

    // AB#892, both guards off: the proof as it was before. A test that fails its first run and
    // passes later because of state that run left is proven red-then-green with no feature.
    [TestClass]
    public class FeatureProofWithoutGuardsTests
    {
        private static StableRedScenario.Outcome _run;

        [ClassInitialize]
        public static async Task Run(TestContext context) => _run = await StableRedScenario.RunAsync(stableRed: false, scratch: false).ConfigureAwait(false);

        [ClassCleanup]
        public static void Cleanup() => StableRedScenario.Cleanup(_run);

        [TestMethod]
        [DataRow("c-temp", DisplayName = "a %TEMP% marker")]
        [DataRow("c-profile", DisplayName = "a LocalApplicationData marker")]
        public void AStatefulTest_IsProvenWithNoFeature(string criterion)
        {
            Assert.AreEqual(RedResult.Assertion, _run.Test(criterion).Red, _run.Describe());
            Assert.AreEqual(GreenResult.Passed, _run.Test(criterion).Green, _run.Describe());
            Assert.AreEqual(CriterionStatus.Pass, _run.Criterion(criterion).Status, _run.Describe());
        }
    }

    // AB#892: the per-process scratch directory itself.
    [TestClass]
    public class ProofScratchTests
    {
        private const string TestId = "P.Tests.T.M";

        private string _root;

        [TestInitialize]
        public void Setup() => _root = Path.Combine(Path.GetTempPath(), $"aqueen-ab892-scratch-{Guid.NewGuid():N}");

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        [TestMethod]
        public async Task EachLease_IsAFreshEmptyDirectory_DeletedOnDispose()
        {
            // Arrange
            var scratch = new ProofScratch(_root, null);

            // Act
            Assert.IsTrue(scratch.TryOpen(out var first, out var failure), failure);
            Assert.IsTrue(scratch.TryOpen(out var second, out failure), failure);
            var firstTemp = first.Overrides["TEMP"];
            var firstExisted = Directory.Exists(firstTemp) && !Directory.EnumerateFileSystemEntries(firstTemp).Any();
            await File.WriteAllTextAsync(Path.Combine(firstTemp, "marker"), "x").ConfigureAwait(false);
            await first.DisposeAsync().ConfigureAwait(false);
            await second.DisposeAsync().ConfigureAwait(false);

            // Assert
            Assert.IsTrue(firstExisted, "made empty");
            Assert.AreNotEqual(firstTemp, second.Overrides["TEMP"]);
            Assert.IsFalse(Directory.Exists(first.Directory));
            Assert.IsFalse(Directory.Exists(second.Directory));
            Assert.AreEqual(0, Directory.EnumerateFileSystemEntries(_root).Count());
        }

        [TestMethod]
        public void TheOverrides_AreTempAndCliHome_NotTheProfileOrNuGet()
        {
            Assert.IsTrue(new ProofScratch(_root, null).TryOpen(out var lease, out _));

            CollectionAssert.AreEquivalent(
                new[] { "TEMP", "TMP", "TMPDIR", "DOTNET_CLI_HOME", "DOTNET_NOLOGO", "DOTNET_SKIP_FIRST_TIME_EXPERIENCE", "DOTNET_GENERATE_ASPNET_CERTIFICATE", "DOTNET_SKIP_WORKLOAD_INTEGRITY_CHECK" },
                lease.Overrides.Keys.ToArray());
            StringAssert.StartsWith(lease.Overrides["DOTNET_CLI_HOME"], lease.Directory + Path.DirectorySeparatorChar);
            StringAssert.StartsWith(lease.Overrides["TEMP"], lease.Directory + Path.DirectorySeparatorChar);
        }

        [TestMethod]
        public void ARelativeRoot_FailsClosed()
        {
            Assert.IsFalse(new ProofScratch("relative-root", null).TryOpen(out var lease, out var failure));
            Assert.IsNull(lease);
            StringAssert.Contains(failure, "is not an absolute path");
        }

        [TestMethod]
        [DataRow(null, true)]
        [DataRow("", true)]
        [DataRow("relative\\scratch", false)]
        public void TheOptions_RefuseARelativeRoot(string root, bool valid)
        {
            var error = ProofScratchOptions.Validate(new ProofScratchOptions { Root = root });

            Assert.AreEqual(valid, error is null, error);
        }

        [TestMethod]
        public void TheDefaultRoot_IsHostOwned_UnderTheAQueenDataDirectory_NotTemp()
        {
            var root = new ProofScratchOptions().RootOrDefault;

            Assert.AreEqual(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AQueen", "proof-scratch"), root);
            Assert.IsFalse(root.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase));
        }

        [TestMethod]
        public async Task ALockedFile_IsRetried_ThenLeftAndLogged_WithoutThrowing()
        {
            // Arrange
            var logger = new CapturingLogger();
            var scratch = new ProofScratch(_root, logger, [TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)]);
            Assert.IsTrue(scratch.TryOpen(out var lease, out _));
            var locked = Path.Combine(lease.Overrides["TEMP"], "locked.bin");

            // Act
            using (new FileStream(locked, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                await lease.DisposeAsync().ConfigureAwait(false);

                // Assert
                Assert.IsTrue(File.Exists(locked), "left behind while locked");
            }
            Assert.AreEqual(1, logger.Warnings.Count, string.Join("; ", logger.Warnings));
            StringAssert.Contains(logger.Warnings[0], lease.Directory);
        }

        // A test process that leaves a locked file in its scratch TEMP: the verdict is read and
        // returned; the cleanup failure is only logged.
        [TestMethod]
        public async Task ALockedScratchFile_DoesNotChangeTheVerdict()
        {
            // Arrange
            var logger = new CapturingLogger();
            var scratch = new ProofScratch(_root, logger, [TimeSpan.FromMilliseconds(10)]);
            var launcher = new TrxLauncher(lockAFile: true);
            var tree = Path.Combine(_root, "tree");
            Directory.CreateDirectory(tree);

            // Act
            SingleTestOutcome outcome;
            try
            {
                outcome = await SingleTestRun.RunAsync(launcher, scratch, "dotnet test", TestId, tree, noBuild: true, TimeSpan.FromMinutes(1), CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                launcher.Release();
            }

            // Assert
            Assert.AreEqual(SingleTestStatus.AssertionFailed, outcome.Status, outcome.Detail);
            Assert.AreEqual(1, logger.Warnings.Count);
        }

        [TestMethod]
        public async Task ASingleTestRun_AndEachCoverageProcess_GetTheirOwnScratch()
        {
            // Arrange
            var scratch = new ProofScratch(_root, null);
            var launcher = new TrxLauncher(lockAFile: false);
            var tree = Path.Combine(_root, "tree");
            Directory.CreateDirectory(tree);

            // Act
            await SingleTestRun.RunAsync(launcher, scratch, "dotnet test --no-restore", TestId, tree, noBuild: true, TimeSpan.FromMinutes(1), CancellationToken.None).ConfigureAwait(false);
            await SingleTestCoverage.RunAsync(launcher, scratch, "dotnet test", "P.Tests.T.Other", tree, new Dictionary<string, IReadOnlySet<int>>(), TimeSpan.FromMinutes(1), CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(3, launcher.Launches.Count, "one test run, then the exact and the contains coverage runs");
            foreach (var launch in launcher.Launches)
            {
                StringAssert.Contains(launch.Arguments, "--no-build");
                StringAssert.StartsWith(launch.EnvironmentOverrides["TEMP"], _root + Path.DirectorySeparatorChar);
            }
            Assert.AreEqual(3, launcher.Launches.Select(l => l.EnvironmentOverrides["TEMP"]).Distinct(StringComparer.Ordinal).Count());
            Assert.AreEqual(0, Directory.EnumerateDirectories(_root).Count(d => !string.Equals(d, tree, StringComparison.Ordinal)), "every scratch directory deleted");
        }

        // Writes a TRX with an assertion failure of P.Tests.T.M into the launch's results
        // directory; lockAFile: also opens a file in the launch's scratch TEMP without sharing and
        // keeps it open until Release.
        private sealed class TrxLauncher(bool lockAFile) : IProcessLauncher
        {
            private static readonly Regex ResultsDir = new("--results-directory \"(?<dir>[^\"]+)\"", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            private static readonly Regex Prefix = new("LogFilePrefix=(?<prefix>[0-9a-f]+)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

            private FileStream _held;

            public List<ProcessLaunch> Launches { get; } = [];

            public async Task<ProcessOutcome> RunAsync(ProcessLaunch launch, CancellationToken ct)
            {
                ArgumentNullException.ThrowIfNull(launch);
                Launches.Add(launch);
                if (lockAFile)
                {
                    _held = new FileStream(Path.Combine(launch.EnvironmentOverrides["TEMP"], "held.bin"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
                }

                var dir = ResultsDir.Match(launch.Arguments).Groups["dir"].Value;
                var prefix = Prefix.Match(launch.Arguments).Groups["prefix"].Value;
                var ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
                var trx = $"<TestRun xmlns=\"{ns}\"><Results><UnitTestResult testId=\"a\" testName=\"M\" outcome=\"Failed\"><Output><ErrorInfo>"
                    + "<Message>Assert.Equal() Failure: Values differ</Message><StackTrace>   at P.Tests.T.M() in C:\\fixture\\T.cs:line 4</StackTrace>"
                    + "</ErrorInfo></Output></UnitTestResult></Results><TestDefinitions><UnitTest id=\"a\" name=\"M\"><TestMethod className=\"P.Tests.T\" name=\"M\" /></UnitTest></TestDefinitions></TestRun>";
                await File.WriteAllTextAsync(Path.Combine(dir, prefix + "_run.trx"), trx, ct).ConfigureAwait(false);
                return new ProcessOutcome(1, string.Empty, string.Empty);
            }

            public void Release() => _held?.Dispose();
        }

        private sealed class CapturingLogger : ILogger
        {
            public List<string> Warnings { get; } = [];

            public IDisposable BeginScope<TState>(TState state) => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
            {
                ArgumentNullException.ThrowIfNull(formatter);
                if (logLevel == LogLevel.Warning)
                {
                    Warnings.Add(formatter(state, exception));
                }
            }
        }
    }
}
