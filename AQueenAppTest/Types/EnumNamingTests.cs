using System.Text.Json;
using AQueen.Types.Enums;
using AQueen.Types.Serialization;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Types
{
    // Each enum has its own JSON naming policy (snake_case / camelCase / PascalCase).
    // This pins exact JSON outputs so the spec docs and the wire format never drift.
    [TestClass]
    public class EnumNamingTests
    {
        private static string Json<T>(T value) => JsonSerializer.Serialize(value, AQueenJson.Options);

        [TestMethod]
        [DataRow(ActionKind.ListFiles, "\"list_files\"")]
        [DataRow(ActionKind.ReadFile, "\"read_file\"")]
        [DataRow(ActionKind.EditFile, "\"edit_file\"")]
        [DataRow(ActionKind.RunTests, "\"run_tests\"")]
        public void ActionKind_UsesSnakeCaseLower(ActionKind value, string expected)
        {
            Assert.AreEqual(expected, Json(value));
        }

        [TestMethod]
        [DataRow(StopReason.EndTurn, "\"end_turn\"")]
        [DataRow(StopReason.ToolUse, "\"tool_use\"")]
        [DataRow(StopReason.MaxTokens, "\"max_tokens\"")]
        [DataRow(StopReason.StopSequence, "\"stop_sequence\"")]
        [DataRow(StopReason.ModelError, "\"model_error\"")]
        public void StopReason_UsesSnakeCaseLower(StopReason value, string expected)
        {
            Assert.AreEqual(expected, Json(value));
        }

        [TestMethod]
        [DataRow(StopCondition.VerificationFailed, "\"verificationFailed\"")]
        [DataRow(StopCondition.ContractViolated, "\"contractViolated\"")]
        [DataRow(StopCondition.MaxStepsExceeded, "\"maxStepsExceeded\"")]
        [DataRow(StopCondition.TimeoutExceeded, "\"timeoutExceeded\"")]
        [DataRow(StopCondition.TokenBudgetExceeded, "\"tokenBudgetExceeded\"")]
        [DataRow(StopCondition.CostBudgetExceeded, "\"costBudgetExceeded\"")]
        [DataRow(StopCondition.ModelError, "\"modelError\"")]
        public void StopCondition_UsesCamelCase(StopCondition value, string expected)
        {
            Assert.AreEqual(expected, Json(value));
        }

        [TestMethod]
        [DataRow(VerificationStatus.Pass, "\"pass\"")]
        [DataRow(VerificationStatus.Fail, "\"fail\"")]
        [DataRow(VerificationStatus.Partial, "\"partial\"")]
        public void VerificationStatus_IsLowercase(VerificationStatus value, string expected)
        {
            Assert.AreEqual(expected, Json(value));
        }

        [TestMethod]
        [DataRow(ActionResultStatus.Ok, "\"ok\"")]
        [DataRow(ActionResultStatus.Error, "\"error\"")]
        public void ActionResultStatus_IsLowercase(ActionResultStatus value, string expected)
        {
            Assert.AreEqual(expected, Json(value));
        }

        [TestMethod]
        [DataRow(OutcomeResult.Success, "\"success\"")]
        [DataRow(OutcomeResult.Failure, "\"failure\"")]
        [DataRow(OutcomeResult.Stopped, "\"stopped\"")]
        public void OutcomeResult_IsLowercase(OutcomeResult value, string expected)
        {
            Assert.AreEqual(expected, Json(value));
        }

        [TestMethod]
        [DataRow(CriticVerdict.Pass, "\"pass\"")]
        [DataRow(CriticVerdict.Concerns, "\"concerns\"")]
        [DataRow(CriticVerdict.Fail, "\"fail\"")]
        public void CriticVerdict_IsLowercase(CriticVerdict value, string expected)
        {
            Assert.AreEqual(expected, Json(value));
        }

        [TestMethod]
        [DataRow(MessageRole.User, "\"user\"")]
        [DataRow(MessageRole.Assistant, "\"assistant\"")]
        public void MessageRole_IsLowercase(MessageRole value, string expected)
        {
            Assert.AreEqual(expected, Json(value));
        }

        [TestMethod]
        public void EnvironmentKind_Ide_SerializesAsIde()
        {
            Assert.AreEqual("\"ide\"", Json(EnvironmentKind.Ide));
        }

        [TestMethod]
        public void AutonomyLevel_Bounded_KeepsPascalCase()
        {
            Assert.AreEqual("\"Bounded\"", Json(AutonomyLevel.Bounded));
        }

        [TestMethod]
        [DataRow(CacheStrategy.None, "\"None\"")]
        [DataRow(CacheStrategy.CacheSystemAndTools, "\"CacheSystemAndTools\"")]
        public void CacheStrategy_KeepsPascalCase(CacheStrategy value, string expected)
        {
            Assert.AreEqual(expected, Json(value));
        }
    }
}
