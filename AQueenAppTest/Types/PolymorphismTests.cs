using System.Text.Json;
using AQueen.Types.Contracts;
using AQueen.Types.Gateway;
using AQueen.Types.Serialization;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Types
{
    // Discriminated unions must emit a "kind" property carrying the spec's
    // discriminator string. These tests pin the on-wire shape so future spec
    // or refactor changes don't silently break ledger compatibility.
    [TestClass]
    public class PolymorphismTests
    {
        [TestMethod]
        public void CheckSpec_ExitCodeCheck_SerializesWithKindFirst()
        {
            CheckSpec check = new ExitCodeCheck("dotnet test", 0);
            var json = JsonSerializer.Serialize(check, AQueenJson.Options);

            using var doc = JsonDocument.Parse(json);
            Assert.AreEqual("exitCode", doc.RootElement.GetProperty("kind").GetString());
            Assert.AreEqual("dotnet test", doc.RootElement.GetProperty("command").GetString());
            Assert.AreEqual(0, doc.RootElement.GetProperty("expected").GetInt32());
        }

        [TestMethod]
        public void CheckSpec_FileUnchangedCheck_RoundTripsAndDispatchesToConcreteType()
        {
            const string json = """{"kind":"fileUnchanged","glob":"tests/**"}""";
            var check = JsonSerializer.Deserialize<CheckSpec>(json, AQueenJson.Options);

            Assert.IsInstanceOfType<FileUnchangedCheck>(check);
            Assert.AreEqual("tests/**", ((FileUnchangedCheck)check).Glob);
        }

        [TestMethod]
        public void BoundSpec_PathGlob_AndCommand_RoundTrip()
        {
            BoundSpec p = new PathGlobBound("src/**");
            BoundSpec c = new CommandBound("dotnet test");

            var pJson = JsonSerializer.Serialize(p, AQueenJson.Options);
            var cJson = JsonSerializer.Serialize(c, AQueenJson.Options);

            StringAssert.Contains(pJson, "\"kind\":\"pathGlob\"");
            StringAssert.Contains(cJson, "\"kind\":\"command\"");

            Assert.IsInstanceOfType<PathGlobBound>(JsonSerializer.Deserialize<BoundSpec>(pJson, AQueenJson.Options));
            Assert.IsInstanceOfType<CommandBound>(JsonSerializer.Deserialize<BoundSpec>(cJson, AQueenJson.Options));
        }

        [TestMethod]
        public void ContentBlock_AllThreeKinds_RoundTrip()
        {
            ContentBlock text = new TextBlock("hello");
            ContentBlock use = new ToolUseBlock("call-1", "edit_file", JsonDocument.Parse("""{"path":"x"}""").RootElement);
            ContentBlock result = new ToolResultBlock("call-1", JsonDocument.Parse("""{"ok":true}""").RootElement, IsError: false);

            var tJson = JsonSerializer.Serialize(text, AQueenJson.Options);
            var uJson = JsonSerializer.Serialize(use, AQueenJson.Options);
            var rJson = JsonSerializer.Serialize(result, AQueenJson.Options);

            StringAssert.Contains(tJson, "\"kind\":\"text\"");
            StringAssert.Contains(uJson, "\"kind\":\"tool_use\"");
            StringAssert.Contains(rJson, "\"kind\":\"tool_result\"");

            Assert.IsInstanceOfType<TextBlock>(JsonSerializer.Deserialize<ContentBlock>(tJson, AQueenJson.Options));
            Assert.IsInstanceOfType<ToolUseBlock>(JsonSerializer.Deserialize<ContentBlock>(uJson, AQueenJson.Options));
            Assert.IsInstanceOfType<ToolResultBlock>(JsonSerializer.Deserialize<ContentBlock>(rJson, AQueenJson.Options));
        }
    }
}
