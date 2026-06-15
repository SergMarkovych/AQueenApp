using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.Engine.Deliberation;
using AQueen.Tests.Mocks;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Time;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#531: the intent -> Task Contract compiler. The compiler asks the model for
    // a ContractDraft via the compile_contract tool, maps it through
    // Planner.BuildContract, and only returns a contract that passes
    // ContractValidator AND carries >= 1 non-empty machine-checkable criterion.
    // FakeModelGateway scripts the responses — no live LLM.
    [TestClass]
    public class ContractCompilerTests
    {
        [TestMethod]
        public async Task CompileAsync_ValidDraftFirstAttempt_ReturnsContractMatchingDraft()
        {
            // Retrieve
            var draft = new JsonObject
            {
                ["goal"] = "make the failing parser test pass",
                ["successCriteria"] = new JsonArray
                {
                    Criterion("tests-pass", "dotnet test exits 0", ExitCodeCheck("dotnet test", 0)),
                },
            };
            var gateway = new FakeModelGateway(_ => CompileResponse(draft));
            var compiler = NewCompiler(gateway);

            // Action
            var contract = await compiler
                .CompileAsync("fix the parser", WorkingDir(), Ulid.New(), domain: null, CancellationToken.None)
                .ConfigureAwait(false);

            // Assert-contains
            Assert.AreEqual(1, gateway.CallCount, "A valid first draft must not retry");
            Assert.AreEqual("make the failing parser test pass", contract.Goal);
            var crit = contract.SuccessCriteria.Single(c => c.Id == "tests-pass");
            Assert.IsInstanceOfType<ExitCodeCheck>(crit.Check);
            Assert.AreEqual("dotnet test", ((ExitCodeCheck)crit.Check).Command);
        }

        [TestMethod]
        public async Task CompileAsync_FirstDraftAllDomainChecks_RetriesAndReturnsValid()
        {
            // Retrieve: first draft is all DomainChecks (no machine-checkable criterion
            // -> ContractValidator rejects). Second draft carries an ExitCodeCheck.
            var invalid = new JsonObject
            {
                ["goal"] = "balance the invoice",
                ["successCriteria"] = new JsonArray
                {
                    Criterion("dom-only", "domain rule", DomainCheckJson("billing", "invoice-balanced")),
                },
            };
            var valid = new JsonObject
            {
                ["goal"] = "balance the invoice",
                ["successCriteria"] = new JsonArray
                {
                    Criterion("tests-pass", "dotnet test exits 0", ExitCodeCheck("dotnet test", 0)),
                },
            };
            var responses = new Queue<JsonObject>([invalid, valid]);
            var gateway = new FakeModelGateway(_ => CompileResponse(responses.Dequeue()));
            var compiler = NewCompiler(gateway);

            // Action
            var contract = await compiler
                .CompileAsync("balance it", WorkingDir(), Ulid.New(), domain: null, CancellationToken.None)
                .ConfigureAwait(false);

            // Assert-contains
            Assert.AreEqual(2, gateway.CallCount, "Invalid first draft must trigger exactly one retry");
            Assert.AreEqual("balance the invoice", contract.Goal);
            Assert.IsTrue(
                contract.SuccessCriteria.Any(c => c.Check is ExitCodeCheck),
                "Returned contract must carry the valid second draft's machine-checkable criterion");
        }

        [TestMethod]
        public async Task CompileAsync_EmptyCriteriaThenValid_Retries()
        {
            // The runtime validator ALLOWS empty criteria; the compiler must NOT.
            var empty = new JsonObject
            {
                ["goal"] = "do the thing",
                ["successCriteria"] = new JsonArray(),
            };
            var valid = new JsonObject
            {
                ["goal"] = "do the thing",
                ["successCriteria"] = new JsonArray
                {
                    Criterion("tests-pass", "dotnet test exits 0", ExitCodeCheck("dotnet test", 0)),
                },
            };
            var responses = new Queue<JsonObject>([empty, valid]);
            var gateway = new FakeModelGateway(_ => CompileResponse(responses.Dequeue()));
            var compiler = NewCompiler(gateway);

            var contract = await compiler
                .CompileAsync("do it", WorkingDir(), Ulid.New(), domain: null, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.AreEqual(2, gateway.CallCount, "Empty-criteria draft must be rejected and retried");
            Assert.IsTrue(contract.SuccessCriteria.Count >= 1);
        }

        [TestMethod]
        public async Task CompileAsync_AllAttemptsInvalid_ThrowsAfterMaxAttempts()
        {
            var invalid = new JsonObject
            {
                ["goal"] = "balance the invoice",
                ["successCriteria"] = new JsonArray
                {
                    Criterion("dom-only", "domain rule", DomainCheckJson("billing", "invoice-balanced")),
                },
            };
            var gateway = new FakeModelGateway(_ => CompileResponse(invalid));
            var compiler = NewCompiler(gateway, maxAttempts: 2);

            var ex = await Assert.ThrowsExactlyAsync<ContractCompilationException>(
                () => compiler.CompileAsync("balance it", WorkingDir(), Ulid.New(), domain: null, CancellationToken.None))
                .ConfigureAwait(false);

            Assert.AreEqual(2, gateway.CallCount, "Compiler must call exactly MaxAttempts times before giving up");
            Assert.AreEqual(2, ex.Attempts);
            StringAssert.Contains(ex.Message, "balance it", "Exception must name the intent");
        }

        [TestMethod]
        public async Task CompileAsync_MissingToolBlock_TreatedAsInvalidNotCrash()
        {
            // A text-only response (no compile_contract tool block) is an invalid
            // attempt, not an unhandled crash. With MaxAttempts=2 and both responses
            // tool-less, it exhausts and throws the domain exception.
            var gateway = new FakeModelGateway(_ => TextOnlyResponse("here is your contract, sort of"));
            var compiler = NewCompiler(gateway, maxAttempts: 2);

            var ex = await Assert.ThrowsExactlyAsync<ContractCompilationException>(
                () => compiler.CompileAsync("fix it", WorkingDir(), Ulid.New(), domain: null, CancellationToken.None))
                .ConfigureAwait(false);

            Assert.AreEqual(2, gateway.CallCount);
            Assert.IsTrue(
                ex.LastViolations.Any(v => v.Contains("compile_contract", StringComparison.Ordinal)),
                "Last violation must name the missing tool call: " + string.Join("; ", ex.LastViolations));
        }

        [TestMethod]
        public async Task CompileAsync_ReturnedContract_PassesContractValidator()
        {
            // Closes the loop: whatever the compiler returns must satisfy the runtime
            // gate it was validated against (zero violations).
            var draft = new JsonObject
            {
                ["goal"] = "make the failing test pass",
                ["successCriteria"] = new JsonArray
                {
                    Criterion("tests-pass", "dotnet test exits 0", ExitCodeCheck("dotnet test", 0)),
                    Criterion("tests-untouched", "tests/ unmodified", FileUnchangedCheckJson("tests/**")),
                },
            };
            var gateway = new FakeModelGateway(_ => CompileResponse(draft));
            var compiler = NewCompiler(gateway);

            var contract = await compiler
                .CompileAsync("fix the test", WorkingDir(), Ulid.New(), domain: null, CancellationToken.None)
                .ConfigureAwait(false);

            var violations = ContractValidator.Validate(contract);
            Assert.AreEqual(0, violations.Count,
                "Compiler must only return contracts that pass the runtime validator: "
                + string.Join("; ", violations));
        }

        [TestMethod]
        public async Task CompileAsync_CriterionMissingCheck_RejectedAsInvalid()
        {
            // A criterion whose `check` property is absent deserializes with a null
            // Check. Even alongside a valid machine-checkable criterion (which would
            // satisfy the runtime validator), the compiler's stricter gate must reject
            // the malformed criterion rather than let it ride into the contract.
            var draft = new JsonObject
            {
                ["goal"] = "fix the parser",
                ["successCriteria"] = new JsonArray
                {
                    Criterion("tests-pass", "dotnet test exits 0", ExitCodeCheck("dotnet test", 0)),
                    new JsonObject { ["id"] = "no-check", ["description"] = "criterion with no check" },
                },
            };
            var gateway = new FakeModelGateway(_ => CompileResponse(draft));
            var compiler = NewCompiler(gateway, maxAttempts: 1);

            var ex = await Assert.ThrowsExactlyAsync<ContractCompilationException>(
                () => compiler.CompileAsync("fix it", WorkingDir(), Ulid.New(), domain: null, CancellationToken.None))
                .ConfigureAwait(false);

            Assert.IsTrue(
                ex.LastViolations.Any(v => v.Contains("check is missing", StringComparison.Ordinal)),
                "A null-Check criterion must be a violation: " + string.Join("; ", ex.LastViolations));
        }

        [TestMethod]
        public async Task CompileAsync_UnregisteredDomain_ThrowsLikePlan()
        {
            // Parity with Planner.Plan: a domain with no registered pack is a bad
            // request and must fail loud (BuildContract throws), not silently produce
            // a domain-less contract. The compiler shares BuildContract, so it inherits
            // the guard.
            var draft = new JsonObject
            {
                ["goal"] = "balance the invoice",
                ["successCriteria"] = new JsonArray
                {
                    Criterion("tests-pass", "dotnet test exits 0", ExitCodeCheck("dotnet test", 0)),
                },
            };
            var gateway = new FakeModelGateway(_ => CompileResponse(draft));
            var compiler = NewCompiler(gateway); // Planner has no domain packs registered

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => compiler.CompileAsync(
                    "balance it", WorkingDir(), Ulid.New(),
                    new DomainContext("nonexistent", JsonDocument.Parse("{}").RootElement),
                    CancellationToken.None))
                .ConfigureAwait(false);
        }

        // --- helpers ---

        // A real working dir is required: Planner.BuildContract enumerates the
        // project layout for the editable glob. The test bin dir works and carries
        // no aqueen-fixture.json, so the standard (non-ambiguous) contract shape is used.
        private static string WorkingDir() => AppContext.BaseDirectory;

        private static ContractCompiler NewCompiler(FakeModelGateway gateway, int maxAttempts = 3)
        {
            var planner = new Planner(TimeProvider.System);
            var options = Options.Create(new ContractCompilerOptions { MaxAttempts = maxAttempts });
            return new ContractCompiler(gateway, planner, options);
        }

        private static JsonObject Criterion(string id, string description, JsonObject check) => new()
        {
            ["id"] = id,
            ["description"] = description,
            ["check"] = check,
        };

        private static JsonObject ExitCodeCheck(string command, int expected) => new()
        {
            ["kind"] = "exitCode",
            ["command"] = command,
            ["expected"] = expected,
        };

        private static JsonObject FileUnchangedCheckJson(string glob) => new()
        {
            ["kind"] = "fileUnchanged",
            ["glob"] = glob,
        };

        private static JsonObject DomainCheckJson(string domainId, string ruleId) => new()
        {
            ["kind"] = "domainCheck",
            ["domainId"] = domainId,
            ["ruleId"] = ruleId,
            ["params"] = new JsonObject(),
        };

        private static ModelResponse CompileResponse(JsonObject draftInput) => new(
            CallId: Ulid.New(),
            ModelId: "fake-model",
            Content:
            [
                new TextBlock("compiling intent"),
                new ToolUseBlock(
                    ToolCallId: "call-1",
                    Name: "compile_contract",
                    Input: JsonSerializer.SerializeToElement(draftInput)),
            ],
            StopReason: StopReason.ToolUse,
            Usage: ZeroUsage(),
            Attempt: 1,
            DurationMs: 1,
            TotalDurationMs: 1);

        private static ModelResponse TextOnlyResponse(string text) => new(
            CallId: Ulid.New(),
            ModelId: "fake-model",
            Content: [new TextBlock(text)],
            StopReason: StopReason.EndTurn,
            Usage: ZeroUsage(),
            Attempt: 1,
            DurationMs: 1,
            TotalDurationMs: 1);

        private static ModelUsage ZeroUsage() => new(
            InputTokens: 0, OutputTokens: 0,
            CacheReadTokens: 0, CacheCreationTokens: 0,
            Cost: new AQueen.Types.Money("USD", "0.000000"));
    }
}
