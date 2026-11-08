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
