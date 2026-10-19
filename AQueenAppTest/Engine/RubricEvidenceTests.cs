using System.Text.Json;
using AQueen.App.Engine.Repair;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ledger;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#800: RubricEvidence.Capture reads the protected tests and the post-run content of
    // every edited path from the working dir for the Critic's L2 prompt.
    [TestClass]
    public class RubricEvidenceTests
    {
        private string _root = string.Empty;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), "aqueen-rubric-evidence-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try
            {
                Directory.Delete(_root, recursive: true);
                if (Directory.Exists(_root + "-escape"))
                {
                    Directory.Delete(_root + "-escape", recursive: true);
                }
            }
            catch (IOException)
            {
                // Best-effort temp cleanup.
            }
        }

        [TestMethod]
        public void Capture_ContractWithoutFileUnchangedCheck_ReturnsNull()
        {
            // Arrange
            var contract = CriticTestBuilders.MinimalContract() with
            {
                Environment = new EnvironmentSpec(EnvironmentKind.Ide, _root, "dotnet test"),
            };
            Write("tests/ATests.cs", "class ATests {}");

            // Act
            var captured = RubricEvidence.Capture(contract, []);

            // Assert
            Assert.IsNull(captured, "no protected test glob means no rubric evidence");
        }

        [TestMethod]
        public void Capture_ReadsGlobMatchesInOrdinalOrder_SkippingBuildOutputBinariesAndOtherDirs()
        {
            // Arrange
            Write("tests/ZTests.cs", "class ZTests {}");
            Write("tests/ATests.cs", "class ATests {}");
            Write("tests/bin/Release/Leaked.cs", "class Leaked {}");
            Write("tests/obj/Gen.cs", "class Gen {}");
            Write("tests/data.bin", "ab\0cd");
            Write("src/Code.cs", "class Code {}");

            // Act
            var captured = RubricEvidence.Capture(ContractAt(_root), []);

            // Assert
            Assert.IsNotNull(captured);
            CollectionAssert.AreEqual(
                new[] { "tests/ATests.cs", "tests/ZTests.cs" },
                captured.Tests.Select(f => f.Path).ToArray());
            Assert.AreEqual("class ATests {}", captured.Tests[0].Content);
            Assert.IsFalse(captured.TestsTruncated);
            Assert.AreEqual(0, captured.ChangedFiles.Count, "an empty ledger edited nothing");
        }

        [TestMethod]
        public void Capture_TestsOverBudget_TruncatesAndFlags()
        {
            // Arrange
            Write("tests/ATests.cs", new string('a', RubricEvidence.MaxTestChars + 50));
            Write("tests/BTests.cs", "class BTests {}");

            // Act
            var captured = RubricEvidence.Capture(ContractAt(_root), []);

            // Assert
            Assert.IsNotNull(captured);
            Assert.IsTrue(captured.TestsTruncated);
            Assert.AreEqual(1, captured.Tests.Count, "the budget is spent by the first file");
            Assert.AreEqual(RubricEvidence.MaxTestChars + RubricEvidence.TruncationMarker.Length, captured.Tests[0].Content.Length);
            StringAssert.EndsWith(captured.Tests[0].Content, RubricEvidence.TruncationMarker);
        }

        [TestMethod]
        public void Capture_TestsExactlyFillBudget_FlagsTheDroppedRemainder()
        {
            // Arrange
            Write("tests/ATests.cs", new string('a', RubricEvidence.MaxTestChars));
            Write("tests/BTests.cs", "class BTests {}");

            // Act
            var captured = RubricEvidence.Capture(ContractAt(_root), []);

            // Assert
            Assert.IsNotNull(captured);
            Assert.AreEqual(1, captured.Tests.Count);
            Assert.AreEqual(RubricEvidence.MaxTestChars, captured.Tests[0].Content.Length, "a file that fits is not cut");
            Assert.IsTrue(captured.TestsTruncated, "BTests.cs was dropped, so the set is truncated");
        }

        [TestMethod]
        public void Capture_ChangedFiles_ReadOkEditsFromDiskInFirstTouchOrder()
        {
            // Arrange
            Write("src/B.cs", "class B { /* final */ }");
            Write("src/A.cs", "class A {}");
            Write("src/Failed.cs", "class Failed {}");
            // A real file in a sibling dir whose name extends the root's: the escape guard,
            // not a missing file, is what keeps it out.
            var escapeDir = _root + "-escape";
            Directory.CreateDirectory(escapeDir);
            File.WriteAllText(Path.Combine(escapeDir, "x.cs"), "class Escaped {}");
            var ledger = new[]
            {
                Entry(ActionKind.ReplaceInFile, "src/B.cs", ActionResultStatus.Ok),
                Entry(ActionKind.ReadFile, "src/A.cs", ActionResultStatus.Ok),
                Entry(ActionKind.EditFile, "src/A.cs", ActionResultStatus.Ok),
                Entry(ActionKind.ReplaceInFile, "src/B.cs", ActionResultStatus.Ok),
                Entry(ActionKind.EditFile, "src/Failed.cs", ActionResultStatus.Error),
                Entry(ActionKind.EditFile, "../" + Path.GetFileName(_root) + "-escape/x.cs", ActionResultStatus.Ok),
                Entry(ActionKind.EditFile, "src/Missing.cs", ActionResultStatus.Ok),
            };

            // Act
            var captured = RubricEvidence.Capture(ContractAt(_root), ledger);

            // Assert
            Assert.IsNotNull(captured);
            CollectionAssert.AreEqual(
                new[] { "src/B.cs", "src/A.cs" },
                captured.ChangedFiles.Select(f => f.Path).ToArray(),
                "Ok edits only, deduplicated, first-touch order; no failed edit, escape or missing file");
            Assert.AreEqual("class B { /* final */ }", captured.ChangedFiles[0].Content, "content is the file on disk");
        }

        [TestMethod]
        public void Capture_MissingWorkingDir_ReturnsEmptyEvidence()
        {
            // Arrange
            var contract = ContractAt(Path.Combine(_root, "does-not-exist"));

            // Act
            var captured = RubricEvidence.Capture(contract, [Entry(ActionKind.EditFile, "src/A.cs", ActionResultStatus.Ok)]);

            // Assert
            Assert.IsNotNull(captured, "the contract still protects a test glob");
            Assert.AreEqual(0, captured.Tests.Count);
            Assert.AreEqual(0, captured.ChangedFiles.Count);
            Assert.IsFalse(captured.TestsTruncated);
        }

        private static ExecutionContract ContractAt(string workingDir)
            => CriticTestBuilders.ContractWithCriteria() with
            {
                Environment = new EnvironmentSpec(EnvironmentKind.Ide, workingDir, "dotnet test"),
            };

        private static ExecutionLedgerEntry Entry(ActionKind kind, string path, ActionResultStatus status)
        {
            var template = CriticTestBuilders.MinimalLedger()[0];
            var input = JsonSerializer.SerializeToElement(new { path });
            return template with
            {
                ChosenAction = new AgentAction(kind, input),
                ActualResult = template.ActualResult with { Status = status },
            };
        }

        private void Write(string relative, string content)
        {
            var path = Path.Combine(_root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }
    }
}
