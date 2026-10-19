using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.Messages;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Types
{
    // AB#805: PendingQuestion is additive on the run API body — omitted when null so a
    // run that is not awaiting input serializes exactly as before. Default web options
    // (no global WhenWritingNull) prove the property-level ignore, not the host's.
    [TestClass]
    public class RunMessagePendingQuestionTests
    {
        private static readonly JsonSerializerOptions WebOptions = new(JsonSerializerDefaults.Web);

        [TestMethod]
        public void NullPendingQuestion_IsOmittedFromJson()
        {
            // Arrange
            var message = new RunMessage { RunId = "run-1", Status = RunStatus.Running };

            // Act
            var node = JsonNode.Parse(JsonSerializer.Serialize(message, WebOptions))!.AsObject();

            // Assert
            Assert.IsFalse(node.ContainsKey("pendingQuestion"), "A null PendingQuestion must not be written.");
        }

        [TestMethod]
        public void SetPendingQuestion_IsWrittenAsCamelCase()
        {
            // Arrange
            var message = new RunMessage { RunId = "run-1", Status = RunStatus.Running, PendingQuestion = "Which env?" };

            // Act
            var node = JsonNode.Parse(JsonSerializer.Serialize(message, WebOptions))!.AsObject();

            // Assert
            Assert.AreEqual("Which env?", node["pendingQuestion"]!.GetValue<string>());
        }
    }
}
