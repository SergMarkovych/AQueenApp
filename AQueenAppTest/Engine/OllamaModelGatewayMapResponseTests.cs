using System.Text.Json;
using AQueen.App.Engine.ModelGateway;
using AQueen.Types.Gateway;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // Covers the response-content mapping in OllamaModelGateway. The interesting
    // case is the inline-tool-call fallback: some Ollama Modelfiles (notably
    // qwen2.5-coder) emit the function call as JSON inside `content` instead of
    // populating `tool_calls[]`. The fallback parses that and synthesizes a
    // ToolUseBlock so AQueen's IDE Ant loop can dispatch the action.
    [TestClass]
    public class OllamaModelGatewayMapResponseTests
    {
        [TestMethod]
        public void MapResponseContent_StructuredToolCall_ProducesToolUseBlock()
        {
            var message = new OllamaModelGateway.OllamaMessage
            {
                Role = "assistant",
                Content = string.Empty,
                ToolCalls =
                [
                    new OllamaModelGateway.OllamaToolCall
                    {
                        Function = new OllamaModelGateway.OllamaFunction
                        {
                            Name = "list_files",
                            Arguments = ParseJson("""{"path":"."}"""),
                        },
                    },
                ],
            };

            var content = OllamaModelGateway.MapResponseContent(message);

            var tool = content.OfType<ToolUseBlock>().Single();
            Assert.AreEqual("list_files", tool.Name);
            Assert.AreEqual(".", tool.Input.GetProperty("path").GetString());
        }

        [TestMethod]
        public void MapResponseContent_PlainText_NoFallback_NoToolUseBlock()
        {
            var message = new OllamaModelGateway.OllamaMessage
            {
                Role = "assistant",
                Content = "I'll think about this for a moment.",
            };

            var content = OllamaModelGateway.MapResponseContent(message);

            Assert.IsFalse(content.OfType<ToolUseBlock>().Any());
            Assert.AreEqual("I'll think about this for a moment.", content.OfType<TextBlock>().Single().Text);
        }

        [TestMethod]
        public void MapResponseContent_InlineJsonInContent_SynthesizesToolUseBlock()
        {
            // Today's qwen2.5-coder:14b failure mode reproduced as a unit test.
            var message = new OllamaModelGateway.OllamaMessage
            {
                Role = "assistant",
                Content = """{"name":"list_files","arguments":{"path":"."}}""",
            };

            var content = OllamaModelGateway.MapResponseContent(message);

            var tool = content.OfType<ToolUseBlock>().Single();
            Assert.AreEqual("list_files", tool.Name);
            Assert.AreEqual(".", tool.Input.GetProperty("path").GetString());
        }

        [TestMethod]
        public void MapResponseContent_InlineJsonWithPreamble_StillSynthesizes()
        {
            var message = new OllamaModelGateway.OllamaMessage
            {
                Role = "assistant",
                Content = "I'll list the files first:\n{\"name\":\"list_files\",\"arguments\":{\"path\":\"src\"}}",
            };

            var content = OllamaModelGateway.MapResponseContent(message);

            var tool = content.OfType<ToolUseBlock>().Single();
            Assert.AreEqual("list_files", tool.Name);
            Assert.AreEqual("src", tool.Input.GetProperty("path").GetString());
        }

        [TestMethod]
        public void MapResponseContent_InlineJsonInCodeFence_StillSynthesizes()
        {
            var message = new OllamaModelGateway.OllamaMessage
            {
                Role = "assistant",
                Content = "```json\n{\"name\":\"read_file\",\"arguments\":{\"path\":\"src/Calculator.cs\"}}\n```",
            };

            var content = OllamaModelGateway.MapResponseContent(message);

            var tool = content.OfType<ToolUseBlock>().Single();
            Assert.AreEqual("read_file", tool.Name);
            Assert.AreEqual("src/Calculator.cs", tool.Input.GetProperty("path").GetString());
        }

        [TestMethod]
        public void MapResponseContent_StructuredAndInlinePresent_DoesNotDuplicate()
        {
            // If tool_calls[] is already populated, don't synthesize a second one
            // from the content text.
            var message = new OllamaModelGateway.OllamaMessage
            {
                Role = "assistant",
                Content = """{"name":"list_files","arguments":{"path":"."}}""",
                ToolCalls =
                [
                    new OllamaModelGateway.OllamaToolCall
                    {
                        Function = new OllamaModelGateway.OllamaFunction
                        {
                            Name = "list_files",
                            Arguments = ParseJson("""{"path":"."}"""),
                        },
                    },
                ],
            };

            var content = OllamaModelGateway.MapResponseContent(message);

            Assert.AreEqual(1, content.OfType<ToolUseBlock>().Count());
        }

        [TestMethod]
        public void MapResponseContent_JsonObjectWithoutName_NoFallback()
        {
            var message = new OllamaModelGateway.OllamaMessage
            {
                Role = "assistant",
                Content = """{"path":"."}""",
            };

            var content = OllamaModelGateway.MapResponseContent(message);

            Assert.IsFalse(content.OfType<ToolUseBlock>().Any());
        }

        [TestMethod]
        public void MapResponseContent_NameButNoArguments_SynthesizesWithEmptyArgs()
        {
            // run_tests has no parameters; the model may emit just {"name":"run_tests"}.
            var message = new OllamaModelGateway.OllamaMessage
            {
                Role = "assistant",
                Content = """{"name":"run_tests"}""",
            };

            var content = OllamaModelGateway.MapResponseContent(message);

            var tool = content.OfType<ToolUseBlock>().Single();
            Assert.AreEqual("run_tests", tool.Name);
            Assert.AreEqual(JsonValueKind.Object, tool.Input.ValueKind);
            Assert.AreEqual(0, tool.Input.EnumerateObject().Count());
        }

        [TestMethod]
        public void MapResponseContent_ParametersFieldInsteadOfArguments_AlsoAccepted()
        {
            // Some chat templates put the JSON Schema-style args under "parameters".
            var message = new OllamaModelGateway.OllamaMessage
            {
                Role = "assistant",
                Content = """{"name":"edit_file","parameters":{"path":"src/Calculator.cs"}}""",
            };

            var content = OllamaModelGateway.MapResponseContent(message);

            var tool = content.OfType<ToolUseBlock>().Single();
            Assert.AreEqual("edit_file", tool.Name);
            Assert.AreEqual("src/Calculator.cs", tool.Input.GetProperty("path").GetString());
        }

        [TestMethod]
        public void MapResponseContent_ThinkingOnlyNoContentNoToolCall_SurfacedAsTextNoFallback()
        {
            var message = new OllamaModelGateway.OllamaMessage
            {
                Role = "assistant",
                Content = string.Empty,
                Thinking = "I should call list_files but I won't.",
            };

            var content = OllamaModelGateway.MapResponseContent(message);

            Assert.IsFalse(content.OfType<ToolUseBlock>().Any());
            StringAssert.Contains(content.OfType<TextBlock>().Single().Text, "[reasoning]");
        }

        private static JsonElement ParseJson(string json) => JsonDocument.Parse(json).RootElement.Clone();
    }
}
