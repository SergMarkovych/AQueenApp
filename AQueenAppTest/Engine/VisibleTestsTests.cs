using AQueen.App.Engine.Repair;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#800: VisibleTests.Capture reads the contract's protected test glob from the
    // working dir for the Critic's L2 prompt.
    [TestClass]
    public class VisibleTestsTests
    {
        private string _root = string.Empty;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), "aqueen-visible-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try
            {
                Directory.Delete(_root, recursive: true);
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
            var captured = VisibleTests.Capture(contract);

            // Assert
            Assert.IsNull(captured, "no protected test glob means no visible test set");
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
            var captured = VisibleTests.Capture(ContractAt(_root));

            // Assert
            Assert.IsNotNull(captured);
            CollectionAssert.AreEqual(
                new[] { "tests/ATests.cs", "tests/ZTests.cs" },
                captured.Files.Select(f => f.Path).ToArray());
            Assert.AreEqual("class ATests {}", captured.Files[0].Content);
            Assert.IsFalse(captured.Truncated);
        }

        [TestMethod]
        public void Capture_OverBudget_TruncatesAndFlags()
        {
            // Arrange
            Write("tests/ATests.cs", new string('a', VisibleTests.MaxChars + 50));
            Write("tests/BTests.cs", "class BTests {}");

            // Act
            var captured = VisibleTests.Capture(ContractAt(_root));

            // Assert
            Assert.IsNotNull(captured);
            Assert.IsTrue(captured.Truncated);
            Assert.AreEqual(1, captured.Files.Count, "the budget is spent by the first file");
            Assert.AreEqual(VisibleTests.MaxChars + VisibleTests.TruncationMarker.Length, captured.Files[0].Content.Length);
            StringAssert.EndsWith(captured.Files[0].Content, VisibleTests.TruncationMarker);
        }

        [TestMethod]
        public void Capture_MissingWorkingDir_ReturnsEmptySet()
        {
            // Arrange
            var contract = ContractAt(Path.Combine(_root, "does-not-exist"));

            // Act
            var captured = VisibleTests.Capture(contract);

            // Assert
            Assert.IsNotNull(captured, "the contract still protects a test glob");
            Assert.AreEqual(0, captured.Files.Count);
            Assert.IsFalse(captured.Truncated);
        }

        private static ExecutionContract ContractAt(string workingDir)
            => CriticTestBuilders.ContractWithCriteria() with
            {
                Environment = new EnvironmentSpec(EnvironmentKind.Ide, workingDir, "dotnet test"),
            };

        private void Write(string relative, string content)
        {
            var path = Path.Combine(_root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }
    }
}
