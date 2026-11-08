using AQueen.App.Engine.Ants.Ide;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#909: the template text for a criterion's check and for a filter that selected no test.
    [TestClass]
    public class AntPromptTemplateCheckTests
    {
        // Only a run that completed, exited 0 and ran no test (or passed none the filter names) is
        // a filter that selected nothing: tests that ran and failed, a crashed testhost, or a
        // non-zero exit with no test (a build that did not finish) are not.
        [TestMethod]
        [DataRow(0, "no test passed", 0, false, true, DisplayName = "exit 0, no test ran")]
        [DataRow(0, "no passed test matches the filter", 2, false, true, DisplayName = "tests passed, none the filter names")]
        [DataRow(1, "no test passed", 3, false, false, DisplayName = "tests ran and failed")]
        [DataRow(1, "no test passed", 0, true, false, DisplayName = "testhost crashed")]
        [DataRow(0, "no test passed", 0, true, false, DisplayName = "aborted, exit 0")]
        [DataRow(0, "no passed test matches the filter", 2, true, false, DisplayName = "aborted, none the filter names")]
        [DataRow(1, "no test passed", 0, false, false, DisplayName = "non-zero exit, no test ran")]
        [DataRow(0, "no TRX was written", 0, false, false, DisplayName = "no TRX")]
        public void SelectedNoTest_OnlyForACompletedRunThatSelectedNothing(int exitCode, string failure, int testsRan, bool aborted, bool expected)
        {
            // Arrange
            var run = new AQueen.App.Engine.Runtime.CriterionRun(exitCode, false, failure, testsRan, [], [], [], RunAborted: aborted);

            // Act
            var selectedNothing = AQueen.App.Engine.Runtime.CriterionCommands.SelectedNoTest(run);

            // Assert
            Assert.AreEqual(expected, selectedNothing);
        }

        [TestMethod]
        public void SelectedNoTest_NoRun_IsFalse()
            => Assert.IsFalse(AQueen.App.Engine.Runtime.CriterionCommands.SelectedNoTest(null));

        private const string Save10Filter = "dotnet test --filter \"FullyQualifiedName~DiscountCodeSave10Tests\"";

        private const string Save10Description = "New tests verify that code SAVE10 takes 10% off the subtotal before tax";

        [TestMethod]
        public void AddFeature_TheTestsPassCheck_ShowsItsCommand_WithoutTheNewTestsSentence()
        {
            // Arrange
            var template = AntPromptTemplateResolver.Template(TaskKind.AddFeature, testsCanBeAdded: true);
            var testsPass = new SuccessCriterion("tests-pass", "the tests pass", new ExitCodeCheck("dotnet test", 0) { RequireBaselineTests = true });

            // Act
            var line = template.DescribeCheck(testsPass);

            // Assert
            Assert.AreEqual("checked by: dotnet test", line);
        }

        [TestMethod]
        public void TestsFrozen_FilterLines_DoNotAskForNewTests()
        {
            // Arrange
            var template = AntPromptTemplateResolver.Template(TaskKind.AddFeature, testsCanBeAdded: false);
            var save10 = new SuccessCriterion("save10", Save10Description, new ExitCodeCheck(Save10Filter, 0));

            // Act
            var line = template.DescribeCheck(save10);
            var selectedNothing = template.FiltersSelectedNothing([new CriterionFilter("save10", "FullyQualifiedName~DiscountCodeSave10Tests")]);

            // Assert
            Assert.AreEqual("checked by: " + Save10Filter, line);
            Assert.AreEqual(string.Empty, selectedNothing);
        }

        [TestMethod]
        public void SelectedNothing_CapsALongFilterExpression()
        {
            // Arrange
            var template = AntPromptTemplateResolver.Template(TaskKind.AddFeature, testsCanBeAdded: true);
            var expression = "FullyQualifiedName~" + new string('A', 300);

            // Act
            var text = template.FiltersSelectedNothing([new CriterionFilter("long", expression)]);

            // Assert
            Assert.AreEqual(
                "\ncriterion long: its filter " + expression[..200] + "... selected no test; name your new test class or method so the filter selects it.",
                text);
        }

        [TestMethod]
        public void DescribeCheck_ANewlineInAQuotedFilter_IsShownOnOneLine()
        {
            // Arrange
            var template = AntPromptTemplateResolver.Template(TaskKind.AddFeature, testsCanBeAdded: true);
            var check = new SuccessCriterion("save10", Save10Description, new ExitCodeCheck("dotnet test --filter \"FullyQualifiedName~Discount\r\nSave10Tests\"", 0));

            // Act
            var line = template.DescribeCheck(check);

            // Assert
            Assert.AreEqual(
                "checked by: dotnet test --filter \"FullyQualifiedName~Discount Save10Tests\" (your new tests for this criterion must be selected by this filter)",
                line);
        }

        [TestMethod]
        public void DescribeCheck_CapsALongCommand()
        {
            // Arrange
            var template = AntPromptTemplateResolver.Template(TaskKind.AddFeature, testsCanBeAdded: false);
            var command = "dotnet test --filter \"FullyQualifiedName~" + new string('A', 300) + "\"";
            var check = new SuccessCriterion("long", "a long filter", new ExitCodeCheck(command, 0));

            // Act
            var line = template.DescribeCheck(check);

            // Assert
            Assert.AreEqual("checked by: " + command[..200] + "...", line);
        }

        [TestMethod]
        public void FixBug_ShowsNoCheck_AndNoSelectedNothingText()
        {
            // Arrange
            var template = AntPromptTemplateResolver.FixBug;
            var save10 = new SuccessCriterion("save10", Save10Description, new ExitCodeCheck(Save10Filter, 0));

            // Act
            var line = template.DescribeCheck(save10);
            var selectedNothing = template.FiltersSelectedNothing([new CriterionFilter("save10", "FullyQualifiedName~DiscountCodeSave10Tests")]);

            // Assert
            Assert.IsNull(line);
            Assert.AreEqual(string.Empty, selectedNothing);
        }
    }
}
