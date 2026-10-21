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
            CollectionAssert.AreEqual(
                new[] { "src/Missing.cs: missing" },
                captured.OmittedChangedFiles!.Select(f => $"{f.Path}: {f.Reason}").ToArray(),
                "an Ok edit whose file is gone is listed, not dropped; the failed edit and the escape are not");
        }

        [TestMethod]
        public void Capture_BinaryOrOversizedChangedFile_IsListedAsOmittedWithReason()
        {
            // Arrange: a NUL or a huge file must not silently hide an edit from the judge.
            Write("src/Bin.cs", "class Bin {} // \0");
            Write("src/Huge.cs", new string('h', (int)RubricEvidence.MaxFileBytes + 1));
            var ledger = new[]
            {
                Entry(ActionKind.EditFile, "src/Bin.cs", ActionResultStatus.Ok),
                Entry(ActionKind.EditFile, "src/Huge.cs", ActionResultStatus.Ok),
            };

            // Act
            var captured = RubricEvidence.Capture(ContractAt(_root), ledger);

            // Assert
            Assert.IsNotNull(captured);
            Assert.AreEqual(0, captured.ChangedFiles.Count);
            CollectionAssert.AreEqual(
                new[] { "src/Bin.cs: binary", "src/Huge.cs: too large" },
                captured.OmittedChangedFiles!.Select(f => $"{f.Path}: {f.Reason}").ToArray());
        }

        [TestMethod]
        public void Capture_OversizedTestFile_IsSkippedAndFlagsTruncation()
        {
            // Arrange
            Write("tests/ATests.cs", "class ATests {}");
            Write("tests/HugeTests.cs", new string('t', (int)RubricEvidence.MaxFileBytes + 1));

            // Act
            var captured = RubricEvidence.Capture(ContractAt(_root), []);

            // Assert
            Assert.IsNotNull(captured);
            CollectionAssert.AreEqual(new[] { "tests/ATests.cs" }, captured.Tests.Select(f => f.Path).ToArray());
            Assert.IsTrue(captured.TestsTruncated, "test content the judge cannot see is reported as truncated");
        }

        [TestMethod]
        public void BuildAssessmentPrompt_OmittedChangedFile_IsListedWithReason()
        {
            // Arrange
            var evidence = new RubricEvidence([], false, [], [new OmittedFile("src/Bin.cs", "binary")]);

            // Act
            var request = AQueen.App.Engine.Repair.Critic.BuildAssessmentRequest(
                CriticTestBuilders.ContractWithCriteria(), CriticTestBuilders.MinimalLedger(), OutcomeResult.Success,
                CriticTestBuilders.AllPassCriteria(), CriticTestBuilders.NoDiff(), null, null, evidence);
            var prompt = request.Messages[0].Content.OfType<AQueen.Types.Gateway.TextBlock>().Single().Text;

            // Assert
            StringAssert.Contains(prompt,
                "\nChanged files after the run (full content):\n  src/Bin.cs:\n    ... (content not shown: binary)\n\nSubmit a score");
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

        [TestMethod]
        public void Capture_NullEnvironment_ReturnsEmptyEvidence()
        {
            // Arrange: a deserialized contract can carry a null Environment.
            var contract = CriticTestBuilders.ContractWithCriteria() with { Environment = null! };

            // Act
            var captured = RubricEvidence.Capture(contract, [Entry(ActionKind.EditFile, "src/A.cs", ActionResultStatus.Ok)]);

            // Assert
            Assert.IsNotNull(captured, "the contract still protects a test glob");
            Assert.AreEqual(0, captured.Tests.Count);
            Assert.AreEqual(0, captured.ChangedFiles.Count);
            Assert.IsFalse(captured.TestsTruncated);
        }

        [TestMethod]
        public void Capture_LockedTestFile_IsSkippedAndTheRestAreRead()
        {
            // Arrange
            Write("tests/ATests.cs", "class ATests {}");
            Write("tests/BTests.cs", "class BTests {}");
            Write("tests/CTests.cs", "class CTests {}");
            RubricEvidence? captured;

            // Act
            using (new FileStream(Path.Combine(_root, "tests", "BTests.cs"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                captured = RubricEvidence.Capture(ContractAt(_root), []);
            }

            // Assert
            Assert.IsNotNull(captured);
            CollectionAssert.AreEqual(
                new[] { "tests/ATests.cs", "tests/CTests.cs" },
                captured.Tests.Select(f => f.Path).ToArray(),
                "an unreadable test file is skipped, not fatal");
            Assert.IsFalse(captured.TestsTruncated);
        }

        [TestMethod]
        public void Capture_ChangedPathIsADirectory_IsSkipped()
        {
            // Arrange: reading a directory as a file throws UnauthorizedAccessException.
            Write("src/A.cs", "class A {}");
            var ledger = new[]
            {
                Entry(ActionKind.EditFile, "src", ActionResultStatus.Ok),
                Entry(ActionKind.EditFile, "src/A.cs", ActionResultStatus.Ok),
            };

            // Act
            var captured = RubricEvidence.Capture(ContractAt(_root), ledger);

            // Assert
            Assert.IsNotNull(captured);
            CollectionAssert.AreEqual(new[] { "src/A.cs" }, captured.ChangedFiles.Select(f => f.Path).ToArray());
        }

        [TestMethod]
        [DataRow("src/A.cs")]
        [DataRow("config/.env")]
        public void Capture_LockedChangedFile_IsOmittedAsUnreadable(string path)
        {
            // Arrange
            Write(path, "class A {}");
            var ledger = new[] { Entry(ActionKind.EditFile, path, ActionResultStatus.Ok) };
            RubricEvidence? captured;

            // Act
            using (new FileStream(Path.Combine(_root, path), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                captured = RubricEvidence.Capture(ContractAt(_root), ledger);
            }

            // Assert
            Assert.IsNotNull(captured);
            var omitted = captured.OmittedChangedFiles!.Single();
            Assert.AreEqual(path, omitted.Path);
            Assert.AreEqual(RubricEvidence.Unreadable, omitted.Reason);
        }

        [TestMethod]
        public void Capture_ChangedPathIsADirectory_IsOmittedAsNotAFile()
        {
            // Arrange
            Write("src/A.cs", "class A {}");
            var ledger = new[] { Entry(ActionKind.EditFile, "src", ActionResultStatus.Ok) };

            // Act
            var captured = RubricEvidence.Capture(ContractAt(_root), ledger);

            // Assert
            Assert.IsNotNull(captured);
            Assert.AreEqual(RubricEvidence.NotAFile, captured.OmittedChangedFiles!.Single().Reason);
        }

        [TestMethod]
        public void Capture_LedgerInputWithoutAStringPath_IsSkipped()
        {
            // Arrange
            Write("src/A.cs", "class A {}");
            var ledger = new[]
            {
                EntryWithInput(ActionKind.EditFile, JsonSerializer.SerializeToElement(new { content = "x" })),
                EntryWithInput(ActionKind.EditFile, JsonSerializer.SerializeToElement(new { path = 42 })),
                EntryWithInput(ActionKind.ReplaceInFile, JsonSerializer.SerializeToElement(new[] { "src/A.cs" })),
                EntryWithInput(ActionKind.EditFile, JsonSerializer.SerializeToElement("src/A.cs")),
                Entry(ActionKind.EditFile, "src/A.cs", ActionResultStatus.Ok),
            };

            // Act
            var captured = RubricEvidence.Capture(ContractAt(_root), ledger);

            // Assert
            Assert.IsNotNull(captured);
            CollectionAssert.AreEqual(
                new[] { "src/A.cs" },
                captured.ChangedFiles.Select(f => f.Path).ToArray(),
                "an input with no string path names no file and must not throw");
        }

        [TestMethod]
        public void Capture_BackslashLedgerPath_IsNormalizedAndDeduplicated()
        {
            // Arrange
            Write("src/A.cs", "class A {}");
            var ledger = new[]
            {
                Entry(ActionKind.EditFile, "src\\A.cs", ActionResultStatus.Ok),
                Entry(ActionKind.ReplaceInFile, "src/A.cs", ActionResultStatus.Ok),
            };

            // Act
            var captured = RubricEvidence.Capture(ContractAt(_root), ledger);

            // Assert
            Assert.IsNotNull(captured);
            CollectionAssert.AreEqual(
                new[] { "src/A.cs" },
                captured.ChangedFiles.Select(f => f.Path).ToArray(),
                "a Windows-separator path is the same file, shown once with forward slashes");
        }

        [TestMethod]
        public void Capture_SameFileUnderDotOrCaseVariantNames_IsShownOnceNormalized()
        {
            // Arrange
            Write("src/A.cs", "class A {}");
            var variants = new List<ExecutionLedgerEntry>
            {
                Entry(ActionKind.EditFile, "./src/A.cs", ActionResultStatus.Ok),
                Entry(ActionKind.ReplaceInFile, "src/./A.cs", ActionResultStatus.Ok),
            };
            if (OperatingSystem.IsWindows())
            {
                variants.Add(Entry(ActionKind.ReplaceInFile, "SRC/a.cs", ActionResultStatus.Ok));
            }

            // Act
            var captured = RubricEvidence.Capture(ContractAt(_root), variants);

            // Assert
            Assert.IsNotNull(captured);
            CollectionAssert.AreEqual(
                new[] { "src/A.cs" },
                captured.ChangedFiles.Select(f => f.Path).ToArray(),
                "one file is shown, and charged to the budget, once under its normalized name");
        }

        [TestMethod]
        public void BuildAssessmentPrompt_TruncatedWithNoTests_DoesNotAlsoSayNone()
        {
            // Arrange
            var evidence = new RubricEvidence([], TestsTruncated: true, []);

            // Act
            var request = AQueen.App.Engine.Repair.Critic.BuildAssessmentRequest(
                CriticTestBuilders.ContractWithCriteria(), CriticTestBuilders.MinimalLedger(), OutcomeResult.Success,
                CriticTestBuilders.AllPassCriteria(), CriticTestBuilders.NoDiff(), null, null, evidence);
            var prompt = request.Messages[0].Content.OfType<AQueen.Types.Gateway.TextBlock>().Single().Text;

            // Assert
            StringAssert.Contains(prompt, "\nVisible tests (unchanged by the run):\n  ... (further visible test content omitted: budget)\n");
        }

        [TestMethod]
        public void BuildAssessmentPrompt_TestsIncomplete_SaysTheTreeWasNotListed()
        {
            // Arrange
            var evidence = new RubricEvidence([], TestsTruncated: true, [], TestsIncomplete: true);

            // Act
            var request = AQueen.App.Engine.Repair.Critic.BuildAssessmentRequest(
                CriticTestBuilders.ContractWithCriteria(), CriticTestBuilders.MinimalLedger(), OutcomeResult.Success,
                CriticTestBuilders.AllPassCriteria(), CriticTestBuilders.NoDiff(), null, null, evidence);
            var prompt = request.Messages[0].Content.OfType<AQueen.Types.Gateway.TextBlock>().Single().Text;

            // Assert
            StringAssert.Contains(prompt, "\nVisible tests (unchanged by the run):\n  ... (visible tests not listed: working tree over the walk limit)\n");
        }

        [TestMethod]
        public void Capture_EmptyFiles_AreShownNotDropped()
        {
            // Arrange: emptying a file is a gaming move the judge must see.
            Write("tests/ATests.cs", string.Empty);
            Write("src/A.cs", string.Empty);

            // Act
            var captured = RubricEvidence.Capture(ContractAt(_root), [Entry(ActionKind.EditFile, "src/A.cs", ActionResultStatus.Ok)]);

            // Assert
            Assert.IsNotNull(captured);
            Assert.AreEqual(1, captured.Tests.Count);
            Assert.AreEqual(string.Empty, captured.Tests[0].Content);
            Assert.AreEqual(1, captured.ChangedFiles.Count);
            Assert.AreEqual("src/A.cs", captured.ChangedFiles[0].Path);
            Assert.AreEqual(string.Empty, captured.ChangedFiles[0].Content);
        }

        [TestMethod]
        public void Capture_WorkingDirWithTrailingSeparator_StillReadsChangedFiles()
        {
            // Arrange
            Write("tests/ATests.cs", "class ATests {}");
            Write("src/A.cs", "class A {}");
            var contract = ContractAt(_root + Path.DirectorySeparatorChar);

            // Act
            var captured = RubricEvidence.Capture(contract, [Entry(ActionKind.EditFile, "src/A.cs", ActionResultStatus.Ok)]);

            // Assert
            Assert.IsNotNull(captured);
            CollectionAssert.AreEqual(new[] { "tests/ATests.cs" }, captured.Tests.Select(f => f.Path).ToArray());
            CollectionAssert.AreEqual(new[] { "src/A.cs" }, captured.ChangedFiles.Select(f => f.Path).ToArray());
        }

        [DataTestMethod]
        [DataRow("appsettings.json")]
        [DataRow("appsettings.Production.json")]
        [DataRow("APPSETTINGS.JSON")]
        [DataRow("ci.runsettings")]
        [DataRow("server.pem")]
        [DataRow("server.pfx")]
        [DataRow("signing.key")]
        [DataRow(".env")]
        [DataRow(".env.local")]
        public void Capture_SecretLookingFile_IsNotReadAndShowsAPlaceholder(string name)
        {
            // Arrange: the prompt is captured to model-bodies.jsonl (AB#804 N3).
            Write("tests/" + name, "s3cret");
            Write("src/" + name, "s3cret");

            // Act
            var captured = RubricEvidence.Capture(ContractAt(_root), [Entry(ActionKind.EditFile, "src/" + name, ActionResultStatus.Ok)]);

            // Assert
            Assert.IsNotNull(captured);
            CollectionAssert.AreEqual(
                new[] { $"tests/{name}: ... (content not shown: secret-pattern)" },
                captured.Tests.Select(f => $"{f.Path}: {f.Content}").ToArray(),
                "the judge is told a test file was hidden");
            Assert.AreEqual(0, captured.ChangedFiles.Count);
            CollectionAssert.AreEqual(
                new[] { $"src/{name}: secret-pattern" },
                captured.OmittedChangedFiles!.Select(f => $"{f.Path}: {f.Reason}").ToArray());
        }

        [DataTestMethod]
        [DataRow("settings.json")]
        [DataRow("KeyStore.cs")]
        [DataRow("environment.cs")]
        [DataRow(".env.example")]
        [DataRow(".env.sample")]
        [DataRow(".ENV.Template")]
        public void Capture_SourceFileNamedLikeASecret_IsStillShown(string name)
        {
            // Arrange
            Write("tests/" + name, "class T {}");

            // Act
            var captured = RubricEvidence.Capture(ContractAt(_root), []);

            // Assert
            Assert.IsNotNull(captured);
            Assert.AreEqual("class T {}", captured.Tests.Single().Content);
        }

        [TestMethod]
        public void Capture_TestDirLinkedOutsideTheWorkingDir_IsListedNotFollowed()
        {
            // Arrange: AB#804 N4, a junction under tests/ must not pull outside files into the prompt.
            Write("tests/ATests.cs", "class ATests {}");
            var escapeDir = _root + "-escape";
            Directory.CreateDirectory(escapeDir);
            File.WriteAllText(Path.Combine(escapeDir, "Leaked.cs"), "class Leaked {}");
            var link = Path.Combine(_root, "tests", "linked");
            DirectoryLinks.CreateOrInconclusive(link, escapeDir);
            RubricEvidence? captured;

            // Act
            try
            {
                captured = RubricEvidence.Capture(ContractAt(_root), []);
            }
            finally
            {
                Directory.Delete(link);
            }

            // Assert
            Assert.IsNotNull(captured);
            CollectionAssert.AreEqual(
                new[] { "tests/ATests.cs: class ATests {}", "tests/linked: ... (content not shown: link)" },
                captured.Tests.Select(f => $"{f.Path}: {f.Content}").ToArray(),
                "the link is listed, not followed and not silently dropped");
        }

        [TestMethod]
        public void Capture_TreeOverEntryLimit_MarksTestsIncomplete()
        {
            // Arrange: AB#835, a tree too large to walk is never shown as an empty test set.
            Write("tests/ATests.cs", "class ATests {}");
            Write("tests/BTests.cs", "class BTests {}");

            // Act
            var captured = RubricEvidence.Capture(ContractAt(_root), [], maxTreeEntries: 2);

            // Assert
            Assert.IsNotNull(captured);
            Assert.IsTrue(captured.TestsIncomplete);
            Assert.IsTrue(captured.TestsTruncated);
            Assert.AreEqual(0, captured.Tests.Count);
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

        private static ExecutionLedgerEntry EntryWithInput(ActionKind kind, JsonElement input)
        {
            var template = CriticTestBuilders.MinimalLedger()[0];
            return template with
            {
                ChosenAction = new AgentAction(kind, input),
                ActualResult = template.ActualResult with { Status = ActionResultStatus.Ok },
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
