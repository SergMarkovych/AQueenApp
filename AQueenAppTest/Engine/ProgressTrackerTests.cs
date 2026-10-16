using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.Engine.Ants.Ide;
using AQueen.Types.Enums;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    [TestClass]
    public class ProgressTrackerTests
    {
        [TestMethod]
        public void ExplorationOfNewPaths_KeepsStreakAtZero()
        {
            var tracker = new ProgressTracker();

            tracker.Observe(ActionKind.ListFiles, ".", ActionResultStatus.Ok, null);
            tracker.Observe(ActionKind.ListFiles, "src", ActionResultStatus.Ok, null);
            tracker.Observe(ActionKind.ReadFile, "src/Calculator.cs", ActionResultStatus.Ok, null);
            tracker.Observe(ActionKind.ReadFile, "tests/CalculatorTests.cs", ActionResultStatus.Ok, null);

            Assert.AreEqual(0, tracker.CurrentStreak);
            Assert.AreEqual(0, tracker.MaxStreak);
        }

        [TestMethod]
        public void RereadsOfSamePath_GrowTheStreak()
        {
            var tracker = new ProgressTracker();

            tracker.Observe(ActionKind.ReadFile, "src/Calculator.cs", ActionResultStatus.Ok, null);
            tracker.Observe(ActionKind.ReadFile, "src/Calculator.cs", ActionResultStatus.Ok, null);
            tracker.Observe(ActionKind.ReadFile, "./src/Calculator.cs", ActionResultStatus.Ok, null);
            tracker.Observe(ActionKind.ReadFile, @"src\Calculator.cs", ActionResultStatus.Ok, null);

            Assert.AreEqual(3, tracker.CurrentStreak, "Equivalent spellings of a seen path are re-reads.");
            Assert.AreEqual(3, tracker.MaxStreak);
        }

        [TestMethod]
        public void RelistOfSeenDirectory_IsNonAdvancing_ButReadingThatPathIsNew()
        {
            var tracker = new ProgressTracker();

            tracker.Observe(ActionKind.ListFiles, "src", ActionResultStatus.Ok, null);
            tracker.Observe(ActionKind.ListFiles, "src/", ActionResultStatus.Ok, null);
            tracker.Observe(ActionKind.ReadFile, "src", ActionResultStatus.Ok, null);

            Assert.AreEqual(0, tracker.CurrentStreak, "Reading and listing are tracked separately.");
            Assert.AreEqual(1, tracker.MaxStreak);
        }

        [TestMethod]
        [DataRow(ActionKind.EditFile)]
        [DataRow(ActionKind.ReplaceInFile)]
        public void OkWrite_ResetsTheStreak(ActionKind writeKind)
        {
            var tracker = new ProgressTracker();
            tracker.Observe(ActionKind.ReadFile, "src/Calculator.cs", ActionResultStatus.Ok, null);
            tracker.Observe(ActionKind.ReadFile, "src/Calculator.cs", ActionResultStatus.Ok, null);
            tracker.Observe(ActionKind.ReadFile, "src/Calculator.cs", ActionResultStatus.Ok, null);

            tracker.Observe(writeKind, "src/Calculator.cs", ActionResultStatus.Ok, null);

            Assert.AreEqual(0, tracker.CurrentStreak);
            Assert.AreEqual(2, tracker.MaxStreak);
        }

        [TestMethod]
        public void RunTests_ChangedOutcomeAdvances_UnchangedOutcomeDoesNot()
        {
            var tracker = new ProgressTracker();

            tracker.Observe(ActionKind.RunTests, null, ActionResultStatus.Ok, "exit=1");
            Assert.AreEqual(0, tracker.CurrentStreak, "The first run_tests is advancing.");

            tracker.Observe(ActionKind.RunTests, null, ActionResultStatus.Ok, "exit=1");
            Assert.AreEqual(1, tracker.CurrentStreak, "An unchanged result is non-advancing.");

            tracker.Observe(ActionKind.RunTests, null, ActionResultStatus.Ok, "exit=0");
            Assert.AreEqual(0, tracker.CurrentStreak, "A changed exit code is advancing.");
            Assert.AreEqual(1, tracker.MaxStreak);
        }

        [TestMethod]
        public void RunTests_SameExitCodeWithChangedCounts_Advances()
        {
            var tracker = new ProgressTracker();
            var threeFailing = ProgressTracker.DescribeTestOutcome(RunTestsOutput(1, "Failed!  - Failed:     3, Passed:     2, Skipped:     0, Total:     5, Duration: 812 ms"));
            var oneFailing = ProgressTracker.DescribeTestOutcome(RunTestsOutput(1, "Failed!  - Failed:     1, Passed:     4, Skipped:     0, Total:     5, Duration: 640 ms"));

            tracker.Observe(ActionKind.RunTests, null, ActionResultStatus.Ok, threeFailing);
            tracker.Observe(ActionKind.ReadFile, "src/Calculator.cs", ActionResultStatus.Ok, null);
            tracker.Observe(ActionKind.ReadFile, "src/Calculator.cs", ActionResultStatus.Ok, null);
            tracker.Observe(ActionKind.RunTests, null, ActionResultStatus.Ok, oneFailing);

            Assert.AreEqual(0, tracker.CurrentStreak);
            Assert.AreEqual(1, tracker.MaxStreak);
        }

        [TestMethod]
        public void DescribeTestOutcome_KeepsExitCodeAndCounts_DropsDuration()
        {
            var first = ProgressTracker.DescribeTestOutcome(RunTestsOutput(1, "Failed!  - Failed:     1, Passed:     4, Skipped:     0, Total:     5, Duration: 812 ms"));
            var second = ProgressTracker.DescribeTestOutcome(RunTestsOutput(1, "Failed!  - Failed:     1, Passed:     4, Skipped:     0, Total:     5, Duration: 2 s"));

            Assert.AreEqual("exit=1;failed=1;passed=4;skipped=0;total=5", first);
            Assert.AreEqual(first, second);
        }

        [TestMethod]
        public void DescribeTestOutcome_OutputWithoutExitCode_IsNull()
        {
            Assert.IsNull(ProgressTracker.DescribeTestOutcome(JsonDocument.Parse("{}").RootElement));
        }

        [TestMethod]
        [DataRow(ActionKind.ReadFile, "src/New.cs")]
        [DataRow(ActionKind.ListFiles, "src/new")]
        [DataRow(ActionKind.EditFile, "src/Calculator.cs")]
        [DataRow(ActionKind.ReplaceInFile, "src/Calculator.cs")]
        [DataRow(ActionKind.RunTests, null)]
        public void ErrorResult_IsNonAdvancing(ActionKind kind, string? path)
        {
            var tracker = new ProgressTracker();

            tracker.Observe(kind, path, ActionResultStatus.Error, "exit=1");

            Assert.AreEqual(1, tracker.CurrentStreak);
            Assert.AreEqual(1, tracker.MaxStreak);
        }

        [TestMethod]
        public void FailedReadOfNewPath_DoesNotMarkItSeen()
        {
            var tracker = new ProgressTracker();

            tracker.Observe(ActionKind.ReadFile, "src/Missing.cs", ActionResultStatus.Error, null);
            tracker.Observe(ActionKind.ReadFile, "src/Missing.cs", ActionResultStatus.Ok, null);

            Assert.AreEqual(0, tracker.CurrentStreak, "The first successful read of a path is advancing even after a failed attempt.");
        }

        [TestMethod]
        public void AskOwner_IsExcludedFromCounting()
        {
            var tracker = new ProgressTracker();
            tracker.Observe(ActionKind.ReadFile, "src/Calculator.cs", ActionResultStatus.Ok, null);
            tracker.Observe(ActionKind.ReadFile, "src/Calculator.cs", ActionResultStatus.Ok, null);

            tracker.Observe(ActionKind.AskOwner, null, ActionResultStatus.Ok, null);
            tracker.Observe(ActionKind.AskOwner, null, ActionResultStatus.Error, null);

            Assert.AreEqual(1, tracker.CurrentStreak, "ask_owner neither advances nor resets.");
        }

        [TestMethod]
        public void MaxStreak_TracksTheLongestStreakAcrossResets()
        {
            var tracker = new ProgressTracker();
            tracker.Observe(ActionKind.ReadFile, "a.cs", ActionResultStatus.Ok, null);
            for (var i = 0; i < 4; i++)
            {
                tracker.Observe(ActionKind.ReadFile, "a.cs", ActionResultStatus.Ok, null);
            }
            tracker.Observe(ActionKind.EditFile, "a.cs", ActionResultStatus.Ok, null);
            for (var i = 0; i < 2; i++)
            {
                tracker.Observe(ActionKind.ReadFile, "a.cs", ActionResultStatus.Ok, null);
            }

            Assert.AreEqual(2, tracker.CurrentStreak);
            Assert.AreEqual(4, tracker.MaxStreak);
        }

        [TestMethod]
        public void EditFile_SameContentTwice_IsNonAdvancing_DifferentContentAdvances()
        {
            var tracker = new ProgressTracker();
            var fixedBody = ProgressTracker.DescribeWriteEffect(ActionKind.EditFile, EditInput("x + y"));
            var otherBody = ProgressTracker.DescribeWriteEffect(ActionKind.EditFile, EditInput("x * y"));

            tracker.Observe(ActionKind.EditFile, "src/Calculator.cs", ActionResultStatus.Ok, fixedBody);
            tracker.Observe(ActionKind.EditFile, "./src/Calculator.cs", ActionResultStatus.Ok, fixedBody);
            Assert.AreEqual(1, tracker.CurrentStreak, "Re-writing content already written this run is not a new artifact.");

            tracker.Observe(ActionKind.EditFile, "src/Calculator.cs", ActionResultStatus.Ok, otherBody);
            Assert.AreEqual(0, tracker.CurrentStreak, "New content is a new artifact.");
        }

        [TestMethod]
        public void ReplaceInFile_EditRevertOscillation_IsNonAdvancingAfterFirstCycle()
        {
            var tracker = new ProgressTracker();
            var forward = ProgressTracker.DescribeWriteEffect(ActionKind.ReplaceInFile, ReplaceInput("x - y", "x * y"));
            var back = ProgressTracker.DescribeWriteEffect(ActionKind.ReplaceInFile, ReplaceInput("x * y", "x - y"));

            for (var cycle = 0; cycle < 3; cycle++)
            {
                tracker.Observe(ActionKind.ReplaceInFile, "src/Calculator.cs", ActionResultStatus.Ok, forward);
                tracker.Observe(ActionKind.ReplaceInFile, "src/Calculator.cs", ActionResultStatus.Ok, back);
            }

            Assert.AreNotEqual(forward, back, "Swapping old/new must give a different fingerprint.");
            Assert.AreEqual(4, tracker.CurrentStreak, "Only the first forward and back writes are new.");
        }

        [TestMethod]
        public void SameWriteToDifferentPath_Advances()
        {
            var tracker = new ProgressTracker();
            var body = ProgressTracker.DescribeWriteEffect(ActionKind.EditFile, EditInput("x + y"));

            tracker.Observe(ActionKind.EditFile, "src/A.cs", ActionResultStatus.Ok, body);
            tracker.Observe(ActionKind.EditFile, "src/B.cs", ActionResultStatus.Ok, body);

            Assert.AreEqual(0, tracker.MaxStreak);
        }

        [TestMethod]
        public void ObserveNonAdvancing_GrowsTheStreak_AndAWriteResetsIt()
        {
            var tracker = new ProgressTracker();

            tracker.ObserveNonAdvancing();
            tracker.ObserveNonAdvancing();
            tracker.Observe(ActionKind.EditFile, "src/A.cs", ActionResultStatus.Ok, "content");

            Assert.AreEqual(0, tracker.CurrentStreak);
            Assert.AreEqual(2, tracker.MaxStreak);
        }

        [TestMethod]
        public void MeasuredMaxStreak_IsNullOnlyWhenMarkedUnmeasured()
        {
            var measured = new ProgressTracker();
            var unmeasured = new ProgressTracker();
            unmeasured.MarkUnmeasured();

            Assert.AreEqual(0, measured.MeasuredMaxStreak);
            Assert.IsNull(unmeasured.MeasuredMaxStreak);
        }

        [TestMethod]
        public void EffectFingerprint_DispatchesByKind()
        {
            var output = RunTestsOutput(1, "Failed!  - Failed:     1, Passed:     4, Skipped:     0, Total:     5");

            Assert.AreEqual("exit=1;failed=1;passed=4;skipped=0;total=5",
                ProgressTracker.EffectFingerprint(ActionKind.RunTests, JsonDocument.Parse("{}").RootElement, output));
            Assert.AreEqual(
                ProgressTracker.DescribeWriteEffect(ActionKind.EditFile, EditInput("x + y")),
                ProgressTracker.EffectFingerprint(ActionKind.EditFile, EditInput("x + y"), JsonDocument.Parse("{}").RootElement));
            Assert.IsNull(ProgressTracker.EffectFingerprint(ActionKind.ReadFile, EditInput("x + y"), output));
        }

        private static JsonElement EditInput(string newContent)
            => JsonSerializer.SerializeToElement(new JsonObject
            {
                ["path"] = "src/Calculator.cs",
                ["oldContent"] = "x - y",
                ["newContent"] = newContent,
            });

        private static JsonElement ReplaceInput(string oldString, string newString)
            => JsonSerializer.SerializeToElement(new JsonObject
            {
                ["path"] = "src/Calculator.cs",
                ["oldString"] = oldString,
                ["newString"] = newString,
            });

        private static JsonElement RunTestsOutput(int exitCode, string stdout)
            => JsonSerializer.SerializeToElement(new JsonObject
            {
                ["command"] = "dotnet test",
                ["exitCode"] = exitCode,
                ["stdout"] = stdout,
                ["stderr"] = string.Empty,
            });
    }
}
