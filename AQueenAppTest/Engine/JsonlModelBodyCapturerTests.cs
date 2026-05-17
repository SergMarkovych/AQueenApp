using System.Text.Json;
using AQueen.App.Engine.ModelGateway;
using AQueen.Types.Ids;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueenAppTest.Engine;

[TestClass]
public class JsonlModelBodyCapturerTests
{
    private static readonly JsonSerializerOptions CaseInsensitiveJson = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private string _tempRoot = string.Empty;

    [TestInitialize]
    public void Setup()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "aqueen-body-capture-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [TestMethod]
    public async Task WriteAsync_AppendsOneJsonLine_WithCallIdAndBothBodies()
    {
        var sut = new JsonlModelBodyCapturer(_tempRoot);
        var runId = Ulid.New();
        var callId = Ulid.New();
        const string reqJson = "{\"model\":\"qwen3-8b\",\"messages\":[]}";
        const string respJson = "{\"choices\":[{\"message\":{\"content\":\"hi\"}}]}";

        await sut.WriteAsync(runId, callId, attempt: 1, reqJson, respJson, CancellationToken.None);

        var path = Path.Combine(_tempRoot, runId.Value, "model-bodies.jsonl");
        Assert.IsTrue(File.Exists(path), "model-bodies.jsonl was not created");

        var lines = await File.ReadAllLinesAsync(path);
        Assert.AreEqual(1, lines.Length);
        var captured = JsonSerializer.Deserialize<CapturedRow>(lines[0], CaseInsensitiveJson);
        Assert.IsNotNull(captured);
        Assert.AreEqual(callId.Value, captured.CallId);
        Assert.AreEqual(1, captured.Attempt);
        Assert.AreEqual(reqJson, captured.RequestJson);
        Assert.AreEqual(respJson, captured.ResponseJson);
    }

    [TestMethod]
    public async Task WriteAsync_MultipleCalls_AppendsLines()
    {
        var sut = new JsonlModelBodyCapturer(_tempRoot);
        var runId = Ulid.New();

        await sut.WriteAsync(runId, Ulid.New(), 1, "{\"a\":1}", "{\"b\":1}", CancellationToken.None);
        await sut.WriteAsync(runId, Ulid.New(), 2, "{\"a\":2}", "{\"b\":2}", CancellationToken.None);
        await sut.WriteAsync(runId, Ulid.New(), 3, "{\"a\":3}", "{\"b\":3}", CancellationToken.None);

        var path = Path.Combine(_tempRoot, runId.Value, "model-bodies.jsonl");
        var lines = await File.ReadAllLinesAsync(path);
        Assert.AreEqual(3, lines.Length);
    }

    [TestMethod]
    public async Task WriteAsync_DifferentRunIds_SeparateFiles()
    {
        var sut = new JsonlModelBodyCapturer(_tempRoot);
        var runA = Ulid.New();
        var runB = Ulid.New();

        await sut.WriteAsync(runA, Ulid.New(), 1, "{}", "{}", CancellationToken.None);
        await sut.WriteAsync(runB, Ulid.New(), 1, "{}", "{}", CancellationToken.None);

        Assert.IsTrue(File.Exists(Path.Combine(_tempRoot, runA.Value, "model-bodies.jsonl")));
        Assert.IsTrue(File.Exists(Path.Combine(_tempRoot, runB.Value, "model-bodies.jsonl")));
    }

    [TestMethod]
    public async Task NullCapturer_WriteAsync_DoesNotTouchDisk()
    {
        var sut = new NullModelBodyCapturer();
        var runId = Ulid.New();

        await sut.WriteAsync(runId, Ulid.New(), 1, "{}", "{}", CancellationToken.None);

        var path = Path.Combine(_tempRoot, runId.Value, "model-bodies.jsonl");
        Assert.IsFalse(File.Exists(path), "NullModelBodyCapturer wrote to disk");
    }

    private sealed record CapturedRow(string CallId, int Attempt, string RequestJson, string ResponseJson);
}
