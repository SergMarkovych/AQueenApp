using System.Text.Json;
using AQueen.App.Engine.ModelGateway;
using AQueen.Types.Gateway;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // Covers response-content mapping in LlamaCppModelGateway. Two interesting
    // cases beyond the OpenAI happy path:
    //   1. tool_calls[].function.arguments is a JSON-encoded STRING (not an
    //      object) per OpenAI spec; we have to JSON.parse it back to the
    //      JsonElement AQueen expects.
    //   2. Inline-content fallback for models that put the call in `content`
    //      instead of populating tool_calls[]:
    //        - [{"name":...,"arguments":{...}}]   xLAM-2 (JSON array)
    //        - {"name":...,"arguments":{...}}    qwen-coder via Ollama-shaped wire
    //        - {{"name":...,"arguments":{...}}}  qwen-coder via llama.cpp Jinja artefact
    [TestClass]
    public class LlamaCppModelGatewayMapResponseTests
    {
        [TestMethod]
        public void MapResponseContent_StructuredToolCall_ParsesArgumentsString()
        {
            // OpenAI spec: function.arguments is a JSON-encoded string. The
            // gateway must round-trip it back to a JsonElement.
            var response = ResponseWithToolCall(name: "list_files", argsJsonString: """{"path":"src"}""");

            var content = LlamaCppModelGateway.MapResponseContent(response);

            var tool = content.OfType<ToolUseBlock>().Single();
            Assert.AreEqual("list_files", tool.Name);
            Assert.AreEqual("src", tool.Input.GetProperty("path").GetString());
        }

        [TestMethod]
        public void MapResponseContent_StructuredToolCall_EmptyArgumentsString_TreatedAsEmptyObject()
        {
            var response = ResponseWithToolCall(name: "run_tests", argsJsonString: "");

            var content = LlamaCppModelGateway.MapResponseContent(response);

            var tool = content.OfType<ToolUseBlock>().Single();
            Assert.AreEqual("run_tests", tool.Name);
            Assert.AreEqual(JsonValueKind.Object, tool.Input.ValueKind);
            Assert.AreEqual(0, tool.Input.EnumerateObject().Count());
        }

        [TestMethod]
        public void MapResponseContent_PlainText_NoToolUseBlock()
        {
            var response = ResponseWithText("Hello, I am thinking.");

            var content = LlamaCppModelGateway.MapResponseContent(response);

            Assert.IsFalse(content.OfType<ToolUseBlock>().Any());
            Assert.AreEqual("Hello, I am thinking.", content.OfType<TextBlock>().Single().Text);
        }

        [TestMethod]
        public void MapResponseContent_xLAMArrayShape_SynthesizesToolUseBlock()
        {
            // xLAM-2 (BFCL #1) emits: [{"name":"list_files","arguments":{"path":""}}]
            var response = ResponseWithText("""[{"name":"list_files","arguments":{"path":"src"}}]""");

            var content = LlamaCppModelGateway.MapResponseContent(response);

            var tool = content.OfType<ToolUseBlock>().Single();
            Assert.AreEqual("list_files", tool.Name);
            Assert.AreEqual("src", tool.Input.GetProperty("path").GetString());
        }

        [TestMethod]
        public void MapResponseContent_BareObjectShape_SynthesizesToolUseBlock()
        {
            // qwen-coder via Ollama-shaped wire: {"name":...,"arguments":...}
            var response = ResponseWithText("""{"name":"read_file","arguments":{"path":"src/Calculator.cs"}}""");

            var content = LlamaCppModelGateway.MapResponseContent(response);

            var tool = content.OfType<ToolUseBlock>().Single();
            Assert.AreEqual("read_file", tool.Name);
            Assert.AreEqual("src/Calculator.cs", tool.Input.GetProperty("path").GetString());
        }

        [TestMethod]
        public void MapResponseContent_DoubleBracedShape_StripsAndSynthesizes()
        {
            // qwen2.5-coder under llama.cpp emits {{...}} literally — strip one
            // level of outer braces and parse the inner object.
            var response = ResponseWithText("""{{"name":"edit_file","arguments":{"path":"src/Calculator.cs"}}}""");

            var content = LlamaCppModelGateway.MapResponseContent(response);

            var tool = content.OfType<ToolUseBlock>().Single();
            Assert.AreEqual("edit_file", tool.Name);
            Assert.AreEqual("src/Calculator.cs", tool.Input.GetProperty("path").GetString());
        }

        [TestMethod]
        public void MapResponseContent_StructuredAndInlinePresent_DoesNotDuplicate()
        {
            // If tool_calls[] is already populated, don't also synthesize from
            // the same content text.
            var response = ResponseWithToolCall(name: "list_files", argsJsonString: """{"path":"."}""");
            response.Choices![0].Message!.Content = """[{"name":"list_files","arguments":{"path":"."}}]""";

            var content = LlamaCppModelGateway.MapResponseContent(response);

            Assert.AreEqual(1, content.OfType<ToolUseBlock>().Count());
        }

        [TestMethod]
        public void MapResponseContent_JsonObjectWithoutName_NoFallback()
        {
            var response = ResponseWithText("""{"path":"."}""");

            var content = LlamaCppModelGateway.MapResponseContent(response);

            Assert.IsFalse(content.OfType<ToolUseBlock>().Any());
        }

        [TestMethod]
        public void MapResponseContent_PreambleThenArray_StillParses()
        {
            var response = ResponseWithText("Let me list the files first:\n[{\"name\":\"list_files\",\"arguments\":{\"path\":\".\"}}]");

            var content = LlamaCppModelGateway.MapResponseContent(response);

            var tool = content.OfType<ToolUseBlock>().Single();
            Assert.AreEqual("list_files", tool.Name);
        }

        [TestMethod]
        public void MapResponseContent_ParametersAlias_AlsoAccepted()
        {
            // Some templates put the args under "parameters" instead of "arguments".
            var response = ResponseWithText("""{"name":"edit_file","parameters":{"path":"src/Calculator.cs"}}""");

            var content = LlamaCppModelGateway.MapResponseContent(response);

            var tool = content.OfType<ToolUseBlock>().Single();
            Assert.AreEqual("edit_file", tool.Name);
            Assert.AreEqual("src/Calculator.cs", tool.Input.GetProperty("path").GetString());
        }

        [TestMethod]
        public void MapResponseContent_EmptyChoices_ReturnsEmpty()
        {
            var response = new LlamaCppModelGateway.OpenAiChatResponse
            {
                Model = "test",
                Choices = [],
            };

            var content = LlamaCppModelGateway.MapResponseContent(response);

            Assert.AreEqual(0, content.Count);
        }

        private static LlamaCppModelGateway.OpenAiChatResponse ResponseWithText(string text)
            => new()
            {
                Model = "test",
                Choices =
                [
                    new LlamaCppModelGateway.OpenAiChoice
                    {
                        Index = 0,
                        Message = new LlamaCppModelGateway.OpenAiMessage
                        {
                            Role = "assistant",
                            Content = text,
                        },
                        FinishReason = "stop",
                    },
                ],
                Usage = new LlamaCppModelGateway.OpenAiUsage { PromptTokens = 100, CompletionTokens = 50, TotalTokens = 150 },
            };

        private static LlamaCppModelGateway.OpenAiChatResponse ResponseWithToolCall(string name, string argsJsonString)
            => new()
            {
                Model = "test",
                Choices =
                [
                    new LlamaCppModelGateway.OpenAiChoice
                    {
                        Index = 0,
                        Message = new LlamaCppModelGateway.OpenAiMessage
                        {
                            Role = "assistant",
                            Content = string.Empty,
                            ToolCalls =
                            [
                                new LlamaCppModelGateway.OpenAiToolCall
                                {
                                    Id = "call_test",
                                    Type = "function",
                                    Function = new LlamaCppModelGateway.OpenAiFunctionCall
                                    {
                                        Name = name,
                                        Arguments = argsJsonString,
                                    },
                                },
                            ],
                        },
                        FinishReason = "tool_calls",
                    },
                ],
                Usage = new LlamaCppModelGateway.OpenAiUsage { PromptTokens = 100, CompletionTokens = 20, TotalTokens = 120 },
            };
    }
}
