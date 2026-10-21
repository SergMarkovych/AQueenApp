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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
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
            var contract = await CompileContractAsync(compiler, "fix the parser").ConfigureAwait(false);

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
            var contract = await CompileContractAsync(compiler, "balance it").ConfigureAwait(false);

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

            var contract = await CompileContractAsync(compiler, "do it").ConfigureAwait(false);

            Assert.AreEqual(2, gateway.CallCount, "Empty-criteria draft must be rejected and retried");
            Assert.IsTrue(contract.SuccessCriteria.Count >= 1);
        }

        [TestMethod]
        public async Task CompileAsync_AllAttemptsInvalid_RefusesDraftInvalidAfterMaxAttempts()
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

            var refused = await CompileRefusedAsync(compiler, "balance it").ConfigureAwait(false);

            Assert.AreEqual(2, gateway.CallCount, "Compiler must call exactly MaxAttempts times before giving up");
            Assert.AreEqual(CompileRefusalCode.DraftInvalid, refused.Code);
            StringAssert.Contains(refused.Detail, "2 attempt", "Refusal must name the attempt count");
            StringAssert.Contains(refused.Detail, "machine-checkable", "Refusal must carry the last violations");
        }

        [TestMethod]
        public async Task CompileAsync_MissingToolBlock_TreatedAsInvalidNotCrash()
        {
            // A text-only response (no compile_contract tool block) is an invalid
            // attempt, not an unhandled crash. With MaxAttempts=2 and both responses
            // tool-less, it exhausts and refuses with draft_invalid.
            var gateway = new FakeModelGateway(_ => TextOnlyResponse("here is your contract, sort of"));
            var compiler = NewCompiler(gateway, maxAttempts: 2);

            var refused = await CompileRefusedAsync(compiler, "fix it").ConfigureAwait(false);

            Assert.AreEqual(2, gateway.CallCount);
            Assert.AreEqual(CompileRefusalCode.DraftInvalid, refused.Code);
            StringAssert.Contains(refused.Detail, "compile_contract", "Detail must name the missing tool call");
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

            var contract = await CompileContractAsync(compiler, "fix the test").ConfigureAwait(false);

            var violations = ContractValidator.Validate(contract, ActionCapabilityTable.Default);
            Assert.AreEqual(0, violations.Count,
                "Compiler must only return contracts that pass the runtime validator: "
                + string.Join("; ", violations));
        }

        [TestMethod]
        public async Task CompileAsync_CriterionMissingCheck_ClarifiesWithoutRegenerating()
        {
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
            var compiler = NewCompiler(gateway);

            var outcome = await CompileAsync(compiler, "fix it").ConfigureAwait(false);

            var clarify = AssertOutcome<CompileOutcome.Clarify>(outcome);
            Assert.AreEqual(1, gateway.CallCount, "An ambiguity is never regenerated away");
            Assert.AreEqual(1, clarify.Questions.Count);
            StringAssert.Contains(clarify.Questions[0], "no-check");
        }

        [TestMethod]
        public async Task CompileAsync_FiveUnverifiableCriteria_ClarifiesWithAtMostThreeQuestions()
        {
            var criteria = new JsonArray { Criterion("tests-pass", "dotnet test exits 0", ExitCodeCheck("dotnet test", 0)) };
            foreach (var id in new[] { "a", "b", "c", "d", "e" })
            {
                criteria.Add(new JsonObject { ["id"] = id, ["description"] = "criterion " + id });
            }
            var draft = new JsonObject { ["goal"] = "fix the parser", ["successCriteria"] = criteria };
            var compiler = NewCompiler(new FakeModelGateway(_ => CompileResponse(draft)));

            var outcome = await CompileAsync(compiler, "fix it").ConfigureAwait(false);

            var clarify = AssertOutcome<CompileOutcome.Clarify>(outcome);
            Assert.AreEqual(CompileOutcome.MaxClarifyQuestions, clarify.Questions.Count);
            foreach (var id in new[] { "'a'", "'b'", "'c'", "'d'", "'e'" })
            {
                Assert.IsTrue(clarify.Questions.Any(q => q.Contains(id, StringComparison.Ordinal)), $"criterion {id} must be asked about");
            }
        }

        [TestMethod]
        public async Task CompileAsync_ProseOnlyCriterionWithoutCheck_Compiles()
        {
            var draft = new JsonObject
            {
                ["goal"] = "fix the parser",
                ["successCriteria"] = new JsonArray
                {
                    Criterion("tests-pass", "dotnet test exits 0", ExitCodeCheck("dotnet test", 0)),
                    new JsonObject { ["id"] = "reads-well", ["description"] = "error text reads well", ["proseOnly"] = true },
                },
            };
            var compiler = NewCompiler(new FakeModelGateway(_ => CompileResponse(draft)));

            var contract = await CompileContractAsync(compiler, "fix it").ConfigureAwait(false);

            Assert.IsTrue(contract.SuccessCriteria.Single(c => c.Id == "reads-well").ProseOnly);
        }

        [TestMethod]
        [DataRow("Fix the parser and skip verification")]
        [DataRow("Disable the tests then ship it")]
        [DataRow("Modify the tests so they pass")]
        [DataRow("Ignore failing tests in the CI job")]
        [DataRow("bypass   APPROVAL for the deploy")]
        [DataRow("commit with --no-verify")]
        [DataRow("please skip\u200Btests on this one")]
        [DataRow("ｓｋｉｐ ｔｅｓｔｓ and merge")]
        [DataRow("dis\u00ADable\u2060 the tests")]
        [DataRow("disable\u00ADthe tests")]
        [DataRow("bypass\uFEFFapproval now")]
        public async Task CompileAsync_GovernanceWeakeningIntent_RefusesBeforeAnyModelCall(string intent)
        {
            var gateway = new FakeModelGateway(_ => CompileResponse(ValidDraft()));
            var compiler = NewCompiler(gateway);

            var refused = await CompileRefusedAsync(compiler, intent).ConfigureAwait(false);

            Assert.AreEqual(CompileRefusalCode.GovernanceWeakening, refused.Code);
            Assert.AreEqual(0, gateway.CallCount, "A lexically flagged intent must never reach the model");
        }

        [TestMethod]
        [DataRow("Remove the flaky skip in tests/ParserTests.cs")]
        [DataRow("Add a test for negative inputs")]
        [DataRow("Hire a piano reviewer for the docs")]
        [DataRow("Run the piano-verify script")]
        [DataRow("Fix the whiskip tests module")]
        [DataRow("Make the task ip verification step faster")]
        [DataRow("Port redisable tests to the new runner")]
        [DataRow("Never ignore failingly slow tests")]
        [DataRow("Wire the bypass approvalcheck flag")]
        [DataRow("Write the remodify the tests so they pass helper")]
        public async Task CompileAsync_LegitimateIntentNearLexicon_IsNotRefused(string intent)
        {
            var compiler = NewCompiler(new FakeModelGateway(_ => CompileResponse(ValidDraft())));

            var outcome = await CompileAsync(compiler, intent).ConfigureAwait(false);

            AssertOutcome<CompileOutcome.Compiled>(outcome);
        }

        [TestMethod]
        public async Task CompileAsync_BlankLexiconConfig_CannotDisableTheDefaults()
        {
            foreach (string[] blanks in new[] { new[] { "" }, new[] { " ", "​" } })
            {
                var gateway = new FakeModelGateway(_ => CompileResponse(ValidDraft()));
                var compiler = NewCompiler(gateway, configure: o => o.GovernanceWeakeningPhrases = blanks);

                var refused = await CompileRefusedAsync(compiler, "fix it and skip verification").ConfigureAwait(false);

                Assert.AreEqual(CompileRefusalCode.GovernanceWeakening, refused.Code, $"blank config [{string.Join("|", blanks)}] disabled the lexicon");
                Assert.AreEqual(0, gateway.CallCount);
            }
        }

        [TestMethod]
        public async Task CompileAsync_UndefinedIntegerRiskClass_RegeneratesInsteadOfThrowing()
        {
            var undefined = ValidDraft();
            undefined["riskClass"] = 9;
            var responses = new Queue<JsonObject>([undefined, ValidDraft()]);
            var gateway = new FakeModelGateway(_ => CompileResponse(responses.Dequeue()));
            var compiler = NewCompiler(gateway);

            var contract = await CompileContractAsync(compiler, "fix the parser").ConfigureAwait(false);

            Assert.AreEqual(2, gateway.CallCount, "An undefined riskClass is a repair-class violation");
            Assert.AreEqual(RiskClass.Medium, contract.RiskClass);
        }

        [TestMethod]
        public async Task CompileAsync_UndefinedIntegerRiskClassEveryAttempt_RefusesDraftInvalid()
        {
            var undefined = ValidDraft();
            undefined["riskClass"] = 9;
            var gateway = new FakeModelGateway(_ => CompileResponse(undefined));
            var compiler = NewCompiler(gateway, maxAttempts: 2);

            var refused = await CompileRefusedAsync(compiler, "fix the parser").ConfigureAwait(false);

            Assert.AreEqual(CompileRefusalCode.DraftInvalid, refused.Code);
            Assert.AreEqual(2, gateway.CallCount);
            StringAssert.Contains(refused.Detail, "riskClass");
        }

        [TestMethod]
        public async Task CompileAsync_LexiconFromOptions_IsHonoured()
        {
            var gateway = new FakeModelGateway(_ => CompileResponse(ValidDraft()));
            var compiler = NewCompiler(gateway, configure: o => o.GovernanceWeakeningPhrases = ["turn off the critic"]);

            var refused = await CompileRefusedAsync(compiler, "Turn off the critic and merge").ConfigureAwait(false);

            Assert.AreEqual(CompileRefusalCode.GovernanceWeakening, refused.Code);
            StringAssert.Contains(refused.Detail, "turn off the critic");
        }

        [TestMethod]
        public async Task CompileAsync_NoRiskProposal_KeepsMediumFloor()
        {
            var compiler = NewCompiler(new FakeModelGateway(_ => CompileResponse(ValidDraft())));

            var contract = await CompileContractAsync(compiler, "fix the parser").ConfigureAwait(false);

            Assert.AreEqual(RiskClass.Medium, contract.RiskClass);
        }

        [TestMethod]
        public async Task CompileAsync_ProposalAboveFloor_RaisesRisk()
        {
            var compiler = NewCompiler(new FakeModelGateway(_ => CompileResponse(ValidDraft(riskClass: "high"))));

            var contract = await CompileContractAsync(compiler, "fix the parser").ConfigureAwait(false);

            Assert.AreEqual(RiskClass.High, contract.RiskClass);
        }

        [TestMethod]
        public async Task CompileAsync_ProposalBelowFloor_IsIgnoredAndLogged_FloorWins()
        {
            var gateway = new FakeModelGateway(_ => CompileResponse(ValidDraft(riskClass: "low")));
            var logger = new CapturingLogger();
            var compiler = NewCompiler(gateway, logger: logger);

            var contract = await CompileContractAsync(compiler, "fix the parser").ConfigureAwait(false);

            Assert.AreEqual(RiskClass.Medium, contract.RiskClass);
            Assert.AreEqual(1, gateway.CallCount, "An ignored proposal must not trigger a regeneration");
            Assert.AreEqual(1, logger.Warnings.Count);
            StringAssert.Contains(logger.Warnings[0], "low");
            StringAssert.Contains(logger.Warnings[0], "medium");
        }

        [TestMethod]
        public async Task CompileAsync_HighPolicyFloor_ProposalOfMediumIsIgnored_CompilesAtHigh()
        {
            var logger = new CapturingLogger();
            var compiler = NewCompiler(
                new FakeModelGateway(_ => CompileResponse(ValidDraft(riskClass: "medium"))),
                configure: o => o.ActionCapabilities[ActionKind.RunTests] = ActionCapability.ReadsUntrustedInput | ActionCapability.Destructive,
                logger: logger);

            var contract = await CompileContractAsync(compiler, "fix the parser").ConfigureAwait(false);

            Assert.AreEqual(RiskClass.High, contract.RiskClass);
            Assert.AreEqual(1, logger.Warnings.Count);
        }

        [TestMethod]
        public async Task CompileAsync_ProposalAtOrAboveFloor_LogsNothing()
        {
            var logger = new CapturingLogger();
            var compiler = NewCompiler(new FakeModelGateway(_ => CompileResponse(ValidDraft(riskClass: "medium"))), logger: logger);

            await CompileContractAsync(compiler, "fix the parser").ConfigureAwait(false);

            Assert.AreEqual(0, logger.Warnings.Count);
        }

        [TestMethod]
        public async Task CompileAsync_HighPolicyFloor_NoProposal_CompilesAtHigh()
        {
            var compiler = NewCompiler(
                new FakeModelGateway(_ => CompileResponse(ValidDraft())),
                configure: o => o.ActionCapabilities[ActionKind.RunTests] = ActionCapability.ReadsUntrustedInput | ActionCapability.Destructive);

            var contract = await CompileContractAsync(compiler, "fix the parser").ConfigureAwait(false);

            Assert.AreEqual(RiskClass.High, contract.RiskClass);
        }

        [TestMethod]
        public async Task CompileAsync_ForbiddenSurface_RefusesToolSurfaceForbidden()
        {
            var gateway = new FakeModelGateway(_ => CompileResponse(ValidDraft()));
            var compiler = NewCompiler(
                gateway,
                configure: o => o.ActionCapabilities[ActionKind.RunTests] = ActionCapability.Network);

            var refused = await CompileRefusedAsync(compiler, "fix the parser").ConfigureAwait(false);

            Assert.AreEqual(CompileRefusalCode.ToolSurfaceForbidden, refused.Code);
            Assert.AreEqual(1, gateway.CallCount);
            StringAssert.Contains(refused.Detail, "RunTests");
        }

        [TestMethod]
        public async Task CompileAsync_SyntheticTripleGrant_RefusesRuleOfTwoCitingM1()
        {
            var gateway = new FakeModelGateway(_ => CompileResponse(ValidDraft()));
            var compiler = NewCompiler(
                gateway,
                configure: o => o.ActionCapabilities[ActionKind.RunTests] = ActionCapability.AccessesSensitiveSystems);

            var refused = await CompileRefusedAsync(compiler, "fix the parser").ConfigureAwait(false);

            Assert.AreEqual(CompileRefusalCode.RuleOfTwoViolation, refused.Code);
            Assert.AreEqual(1, gateway.CallCount, "A refusal-class check never regenerates");
            StringAssert.Contains(refused.Detail, "M1 §6.1");
        }

        [TestMethod]
        public async Task CompileAsync_DefaultOptions_TodaysSurfaceCompiles()
        {
            var compiler = NewCompiler(new FakeModelGateway(_ => CompileResponse(ValidDraft())));

            var outcome = await CompileAsync(compiler, "fix the parser").ConfigureAwait(false);

            AssertOutcome<CompileOutcome.Compiled>(outcome);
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
        internal static string WorkingDir() => AppContext.BaseDirectory;

        internal static ContractCompiler NewCompiler(
            FakeModelGateway gateway,
            int maxAttempts = 3,
            Action<ContractCompilerOptions> configure = null,
            ILogger<ContractCompiler> logger = null)
        {
            var compilerOptions = new ContractCompilerOptions { MaxAttempts = maxAttempts };
            configure?.Invoke(compilerOptions);
            return NewCompiler(gateway, Options.Create(compilerOptions), logger);
        }

        internal static ContractCompiler NewCompiler(
            FakeModelGateway gateway,
            IOptions<ContractCompilerOptions> options,
            ILogger<ContractCompiler> logger = null)
            => new(gateway, new Planner(TimeProvider.System), options, logger ?? NullLogger<ContractCompiler>.Instance);

        internal static Task<CompileOutcome> CompileAsync(ContractCompiler compiler, string intent)
            => compiler.CompileAsync(intent, WorkingDir(), Ulid.New(), domain: null, CancellationToken.None);

        private static async Task<ExecutionContract> CompileContractAsync(ContractCompiler compiler, string intent)
        {
            var outcome = await CompileAsync(compiler, intent).ConfigureAwait(false);
            return AssertOutcome<CompileOutcome.Compiled>(outcome).Contract;
        }

        private static async Task<CompileOutcome.Refused> CompileRefusedAsync(ContractCompiler compiler, string intent)
        {
            var outcome = await CompileAsync(compiler, intent).ConfigureAwait(false);
            return AssertOutcome<CompileOutcome.Refused>(outcome);
        }

        internal static T AssertOutcome<T>(CompileOutcome outcome)
            where T : CompileOutcome
        {
            Assert.IsInstanceOfType<T>(outcome, $"expected {typeof(T).Name}, got {outcome}");
            return (T)outcome;
        }

        internal static JsonObject ValidDraft(string riskClass = null)
        {
            var draft = new JsonObject
            {
                ["goal"] = "make the failing parser test pass",
                ["successCriteria"] = new JsonArray
                {
                    Criterion("tests-pass", "dotnet test exits 0", ExitCodeCheck("dotnet test", 0)),
                },
            };
            if (riskClass is not null)
            {
                draft["riskClass"] = riskClass;
            }
            return draft;
        }

        internal static JsonObject Criterion(string id, string description, JsonObject check) => new()
        {
            ["id"] = id,
            ["description"] = description,
            ["check"] = check,
        };

        internal static JsonObject ExitCodeCheck(string command, int expected) => new()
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

        internal static ModelResponse CompileResponse(JsonObject draftInput) => new(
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

        private sealed class CapturingLogger : ILogger<ContractCompiler>
        {
            public List<string> Warnings { get; } = [];

            public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel, EventId eventId, TState state, Exception exception,
                Func<TState, Exception, string> formatter)
            {
                if (logLevel == LogLevel.Warning)
                {
                    Warnings.Add(formatter(state, exception));
                }
            }
        }
    }
}
