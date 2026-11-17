using System.Reflection;
using System.Text.Json.Nodes;
using AQueen.App.Engine.Deliberation;
using AQueen.Tests.Mocks;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#912 (ADR-0025 D0, D6): on an "Add a feature" compile (TaskKind AddFeature, set only while
    // FeatureTasks:Enabled is on) a project name does not defeat the vague-goal refusal, a goal bound
    // only by prose is a product question, and every compile question is a product question. Every
    // other compile is byte-identical, pinned here by the flag-off goldens.
    [TestClass]
    public class ProductQuestionTests
    {
        private static readonly string[] BannedWords = ["command", "filter", "dotnet", "exit code", "prose-only", "FullyQualifiedName"];

        private const string WhatWouldYouSee =
            "What would you see working once this is done? (a) Something you could try and the result you'd expect, for example 'SAVE10 takes 10% off the total' (recommended). (b) A smaller first step you could check the same way.";

        [TestMethod]
        [DataRow("Make invoice-calc better.")]
        [DataRow("Make Invoice.Calc nicer")]
        [DataRow("Improve src/Invoice.Calc/Pricing.cs")]
        public async Task Fb3_AFeatureGoalNamingOnlyTheProject_IsRefusedNoObservableSignal_WithoutAModelCall(string goal)
        {
            // Retrieve
            var dir = InvoiceCalcProject();
            var (gateway, requests) = KindAwareCompileTests.Recording(CompilerLiveTests.Fb2Draft());
            var compiler = FeatureCompiler(gateway);

            // Action
            var outcome = await compiler.CompileAsync(goal, dir, Ulid.New(), null, FeatureContext(), CancellationToken.None).ConfigureAwait(false);

            // Assert
            var refused = ContractCompilerTests.AssertOutcome<CompileOutcome.Refused>(outcome);
            Assert.AreEqual(CompileRefusalCode.NoObservableSignal, refused.Code);
            Assert.AreEqual(0, requests.Count);
        }

        [TestMethod]
        public async Task Fb3_FixBugCompile_StillReadsTheProjectNameAsASubject()
        {
            // Retrieve
            var dir = InvoiceCalcProject();
            var (gateway, _) = KindAwareCompileTests.Recording(ContractCompilerTests.ValidDraft());
            var compiler = FeatureCompiler(gateway);

            // Action
            var outcome = await compiler.CompileAsync("Make invoice-calc better.", dir, Ulid.New(), null, FeatureContext() with { TaskKind = TaskKind.FixBug }, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(outcome is CompileOutcome.Refused { Code: CompileRefusalCode.NoObservableSignal }, outcome.ToString());
        }

        [TestMethod]
        [DataRow("Make invoice-calc apply SAVE10 before tax")]
        [DataRow("Add discount codes to src/Invoice.Calc/Pricing.cs")]
        public async Task AFeatureGoalWithASubjectBesideTheProjectName_IsNotRefusedForSignal(string goal)
        {
            // Retrieve
            var dir = InvoiceCalcProject();
            var (gateway, _) = KindAwareCompileTests.Recording(CompilerLiveTests.Fb2Draft());
            var compiler = FeatureCompiler(gateway);

            // Action
            var outcome = await compiler.CompileAsync(goal, dir, Ulid.New(), null, FeatureContext(), CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(outcome is CompileOutcome.Refused { Code: CompileRefusalCode.NoObservableSignal }, outcome.ToString());
        }

        // The tree holds Better.cs: a name made only of vague words is never left out.
        [TestMethod]
        [DataRow(TaskKind.FixBug)]
        [DataRow(TaskKind.AddFeature)]
        public async Task MakeItBetter_IsRefusedAsBefore_InEveryKind(TaskKind kind)
        {
            // Retrieve
            var dir = InvoiceCalcProject();
            var (gateway, requests) = KindAwareCompileTests.Recording(CompilerLiveTests.Fb2Draft());
            var compiler = FeatureCompiler(gateway);

            // Action
            var outcome = await compiler.CompileAsync("Make it better", dir, Ulid.New(), null, FeatureContext() with { TaskKind = kind }, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var refused = ContractCompilerTests.AssertOutcome<CompileOutcome.Refused>(outcome);
            Assert.AreEqual(CompileRefusalCode.NoObservableSignal, refused.Code);
            Assert.AreEqual("intent names no observable outcome, not even as prose", refused.Detail);
            Assert.AreEqual(0, requests.Count);
        }

        [TestMethod]
        [DataRow("prose")]
        [DataRow("prose-and-whole-suite")]
        public async Task AFeatureDraftBoundOnlyByProse_IsSentBackFirst_ThenClarifiedWithAProductQuestion(string shape)
        {
            // Retrieve
            var dir = SampleProjectCopy.Create(Path.Combine(_root, "fb2"));
            var draft = shape == "prose" ? ProseDraft() : ProseDraft(ContractCompilerTests.Criterion("c-suite", "the tests pass", ContractCompilerTests.ExitCodeCheck("dotnet test", 0)));
            var (gateway, requests) = KindAwareCompileTests.Recording(draft);
            var compiler = FeatureCompiler(gateway);

            // Action
            var outcome = await compiler.CompileAsync(FeatureFb2Tests.Goal, dir, Ulid.New(), null, FeatureContext(), CancellationToken.None).ConfigureAwait(false);

            // Assert
            var clarify = ContractCompilerTests.AssertOutcome<CompileOutcome.Clarify>(outcome);
            CollectionAssert.AreEqual(new[] { WhatWouldYouSee }, clarify.Questions.ToArray());
            CollectionAssert.AreEqual(new[] { AmbiguityTrigger.UnverifiableCriterion }, clarify.Triggers.ToArray());
            Assert.AreEqual(3, requests.Count, "each draft was sent back first");
            StringAssert.Contains(KindAwareCompileTests.UserPrompt(requests[1]), "no criterion runs a new test");
        }

        [TestMethod]
        public async Task AFeatureDraftBoundOnlyByProse_ThenANewTest_Compiles()
        {
            // Retrieve
            var dir = SampleProjectCopy.Create(Path.Combine(_root, "fb2"));
            var (gateway, requests) = KindAwareCompileTests.Recording(ProseDraft(), CompilerLiveTests.Fb2Draft());
            var compiler = FeatureCompiler(gateway);

            // Action
            var outcome = await compiler.CompileAsync(FeatureFb2Tests.Goal, dir, Ulid.New(), null, FeatureContext(), CancellationToken.None).ConfigureAwait(false);

            // Assert
            ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome);
            Assert.AreEqual(2, requests.Count);
        }

        [TestMethod]
        public async Task AFeatureDraftFilteringOnExistingTests_BesideProse_IsStillRefusedNoNewTestCheck()
        {
            // Retrieve
            var dir = SampleProjectCopy.Create(Path.Combine(_root, "fb2"));
            var existing = ContractCompilerTests.Criterion("c-calc", "the calculator still adds", ContractCompilerTests.ExitCodeCheck("dotnet test --filter \"FullyQualifiedName~SampleProject.Tests.CalculatorTests\"", 0));
            var (gateway, requests) = KindAwareCompileTests.Recording(ProseDraft(existing));
            var compiler = FeatureCompiler(gateway);

            // Action
            var outcome = await compiler.CompileAsync(FeatureFb2Tests.Goal, dir, Ulid.New(), null, FeatureContext(), CancellationToken.None).ConfigureAwait(false);

            // Assert
            var refused = ContractCompilerTests.AssertOutcome<CompileOutcome.Refused>(outcome);
            Assert.AreEqual(CompileRefusalCode.NoNewTestCheck, refused.Code);
            StringAssert.StartsWith(refused.Detail, "Couldn't turn this goal into checks that new tests can prove.");
            Assert.AreEqual(3, requests.Count);
            StringAssert.Contains(KindAwareCompileTests.UserPrompt(requests[1]), "matches tests that exist today");
        }

        [TestMethod]
        public async Task Fb4_AddTestsForTheDiscountCodes_CompilesWithoutAQuestion()
        {
            // Retrieve
            var dir = SampleProjectCopy.Create(Path.Combine(_root, "fb2"));
            var (gateway, requests) = KindAwareCompileTests.Recording(CompilerLiveTests.Fb2Draft());
            var compiler = FeatureCompiler(gateway);

            // Action
            var outcome = await compiler.CompileAsync(FeatureFb2Tests.Goal + ". Add tests for the discount codes.", dir, Ulid.New(), null, FeatureContext(), CancellationToken.None).ConfigureAwait(false);

            // Assert
            ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome);
            Assert.AreEqual(1, requests.Count);
        }

        [TestMethod]
        [DataRow("unchecked")]
        [DataRow("already-green")]
        [DataRow("not-tried")]
        [DataRow("refactor")]
        [DataRow("endpoint")]
        [DataRow("new-test")]
        [DataRow("budget")]
        [DataRow("outside-folder")]
        [DataRow("other-project")]
        [DataRow("owner-check")]
        [DataRow("unclear-filter")]
        [DataRow("owner-check-command")]
        [DataRow("unclear-filter-command")]
        [DataRow("unchecked-command")]
        [DataRow("divergence")]
        public async Task EveryQuestion_IsTheGolden_FlagOffAndFlagOn(string scenario)
        {
            // Retrieve
            var (intent, drafts, context) = Scenario(scenario);
            var engine = ContractCompilerTests.NewCompiler(AmbiguityTriggerTests.Sequence(drafts).Gateway);
            var owner = ContractCompilerTests.NewCompiler(AmbiguityTriggerTests.Sequence(drafts).Gateway);

            // Action
            var flagOff = await AmbiguityTriggerTests.CompileAsync(engine, intent, context).ConfigureAwait(false);
            var flagOn = await AmbiguityTriggerTests.CompileAsync(owner, intent, context with { TaskKind = TaskKind.AddFeature }).ConfigureAwait(false);

            // Assert
            var (engineQuestions, ownerQuestions) = Goldens[scenario];
            CollectionAssert.AreEqual(engineQuestions, ContractCompilerTests.AssertOutcome<CompileOutcome.Clarify>(flagOff).Questions.ToArray(), string.Join(" | ", ((CompileOutcome.Clarify)flagOff).Questions));
            var asked = ContractCompilerTests.AssertOutcome<CompileOutcome.Clarify>(flagOn).Questions.ToArray();
            CollectionAssert.AreEqual(ownerQuestions, asked, string.Join(" | ", asked));
            AssertProductQuestions(asked);
        }

        [TestMethod]
        public void EveryOwnerQuestion_IsAProductQuestion_WithTheRecommendedAnswerFirst()
        {
            // Retrieve
            var methods = typeof(OwnerQuestions).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .Where(m => m.ReturnType == typeof(string))
                .ToList();

            // Action
            var questions = methods.Select(m => (string)m.Invoke(null, [.. m.GetParameters().Select(p => SampleArgument(p.ParameterType))])).ToList();

            // Assert
            Assert.IsTrue(questions.Count >= 14, string.Join(", ", methods.Select(m => m.Name)));
            AssertProductQuestions(questions);
        }

        [TestMethod]
        [DataRow("dotnet build exits 0", "dotnet build")]
        [DataRow("dotnet test --filter \"Category=Slow\" passes", "dotnet test --filter \"Category=Slow\"")]
        [DataRow("`npm test` passes", "npm test")]
        [DataRow("the suite exits cleanly", "dotnet test")]
        [DataRow("run-checks.ps1 reports no errors", "pwsh run-checks.ps1")]
        public void OwnerQuestions_NeverQuoteADescriptionThatNamesHowItIsChecked(string description, string command)
        {
            // Retrieve — the model writes the description, often in the shape of its check.
            var criterion = new SuccessCriterion("c-x", description, new ExitCodeCheck(command, 0));

            // Action
            string[] questions =
            [
                OwnerQuestions.HowWouldYouKnow(criterion),
                OwnerQuestions.HowWouldYouKnow([criterion, criterion with { Id = "c-y" }]),
                OwnerQuestions.UnusableCheck(criterion),
                OwnerQuestions.UnclearToday(criterion),
            ];

            // Assert
            AssertProductQuestions(questions);
            Assert.IsFalse(questions.Any(q => q.Contains(description, StringComparison.OrdinalIgnoreCase)), string.Join(" | ", questions));
        }

        [TestMethod]
        public void TreeNames_SkipBuildFoldersAndLinks_AndStopAtTheCap()
        {
            // Retrieve — a goal word that exists only behind a link or in bin/ must not count as a project name.
            var dir = Directory.CreateDirectory(Path.Combine(_root, "shop")).FullName;
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(dir, "src")).FullName, "Pricing.cs"), "");
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(dir, "bin")).FullName, "Checkout.cs"), "");
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(dir, "obj")).FullName, "Refunds.cs"), "");
            var outside = Directory.CreateDirectory(Path.Combine(_root, "other-repo")).FullName;
            File.WriteAllText(Path.Combine(outside, "Loyalty.cs"), "");
            var link = Path.Combine(dir, "vendor");
            CreateDirectoryLinkOrInconclusive(link, outside);
            // Named to sort after src/, so the cap is reached only after the project's own names.
            var many = Directory.CreateDirectory(Path.Combine(dir, "zz-many")).FullName;
            for (var i = 0; i < 5100; i++)
            {
                File.WriteAllText(Path.Combine(many, $"f{i}.txt"), "");
            }

            // Action
            var names = Planner.TreeNames(dir);

            // Assert
            Assert.AreEqual("shop", names[0]);
            CollectionAssert.Contains(names, "Pricing");
            foreach (var hidden in new[] { "Checkout", "Checkout.cs", "Refunds", "Loyalty", "Loyalty.cs", "vendor", "bin", "obj" })
            {
                CollectionAssert.DoesNotContain(names, hidden);
            }
            Assert.IsLessThanOrEqualTo(1 + (2 * 5000), names.Count);
        }

        private readonly List<string> _links = [];

        // Symbolic links need Developer Mode/admin on Windows; a directory junction does not, so
        // fall back to `mklink /J`. Inconclusive (never a silent pass) when neither can be made.
        private void CreateDirectoryLinkOrInconclusive(string link, string target)
        {
            _links.Add(link);
            try
            {
                Directory.CreateSymbolicLink(link, target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                if (!OperatingSystem.IsWindows())
                {
                    Assert.Inconclusive($"symlink could not be created here: {ex.GetType().Name}");
                }

                var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using var process = System.Diagnostics.Process.Start(psi);
                process.WaitForExit();
            }

            if (new DirectoryInfo(link).LinkTarget is null)
            {
                Assert.Inconclusive("neither a symlink nor a junction could be created here.");
            }
        }

        private static void AssertProductQuestions(IEnumerable<string> questions)
        {
            foreach (var question in questions)
            {
                foreach (var banned in BannedWords)
                {
                    Assert.IsFalse(question.Contains(banned, StringComparison.OrdinalIgnoreCase), $"'{banned}' in: {question}");
                }
                var recommended = question.IndexOf(" (recommended). (b) ", StringComparison.Ordinal);
                var first = question.IndexOf("? (a) ", StringComparison.Ordinal);
                Assert.IsTrue(first > 0 && recommended > first, question);
            }
        }

        private static object SampleArgument(Type type)
        {
            var criterion = new SuccessCriterion("c-total", "the total shows the discount", null);
            if (type == typeof(SuccessCriterion))
            {
                return criterion;
            }
            if (type == typeof(IEnumerable<SuccessCriterion>))
            {
                return new[] { criterion, criterion with { Id = "c-unknown", Description = "an unknown code is rejected" } };
            }
            if (type == typeof(string))
            {
                return "Billing";
            }
            if (type == typeof(StatedBound))
            {
                return new StatedBound(BudgetDimension.Time, 600m, "10 minutes");
            }
            Assert.Fail($"no sample for a {type.Name} parameter; add one so the scan covers the new question");
            return null;
        }

        private static (string Intent, JsonObject[] Drafts, CompileContext Context) Scenario(string scenario)
        {
            var red = AmbiguityTriggerTests.Context(green: false);
            var valid = ContractCompilerTests.ValidDraft();
            return scenario switch
            {
                "unchecked" => ("Fix the parser", [AmbiguityTriggerTests.Draft(AmbiguityTriggerTests.TestsPass(), new JsonObject { ["id"] = "c-total", ["description"] = "the total shows the discount" })], red),
                "already-green" => ("Fix the latent overflow in Checksum.Compute", [valid], AmbiguityTriggerTests.Context(green: true)),
                "not-tried" => ("Fix the latent overflow in Checksum.Compute", [valid], CompileContext.Default with { BaselineUnavailable = true }),
                "refactor" => ("Refactor OrderTotal into smaller methods", [valid], red),
                "endpoint" => ("Add a new endpoint that returns the order total", [valid], red),
                "new-test" => ("Fix the parser and add a regression test for empty input", [valid], red),
                "budget" => ("Fix the parser and finish within 10 minutes", [valid], red),
                "outside-folder" => (@"Fix the parser in D:\OtherRepo\src\Parser.cs", [valid], red),
                "other-project" => ("Also fix the parser in the Billing project", [valid], red with { ForeignScopes = [new CompileScope("Billing", @"C:\work\billing", "tg-ops-42")] }),
                "owner-check" => ("Fix the parser so `dotnet build` passes", [AmbiguityTriggerTests.Draft(AmbiguityTriggerTests.TestsPass(), ContractCompilerTests.Criterion("c-build", "the parser builds", ContractCompilerTests.ExitCodeCheck("dotnet build", 0)))], red),
                "unclear-filter" => ("Fix the parser", [AmbiguityTriggerTests.Draft(AmbiguityTriggerTests.TestsPass(), ContractCompilerTests.Criterion("c-slow", "the slow parser cases pass", ContractCompilerTests.ExitCodeCheck("dotnet test --filter \"Category=Slow\"", 0)))], red with { KnownTests = ["Parser.Tests.ParserTests.Parses"] }),
                "owner-check-command" => ("Fix the parser so `dotnet build` passes", [AmbiguityTriggerTests.Draft(AmbiguityTriggerTests.TestsPass(), ContractCompilerTests.Criterion("c-build", "dotnet build exits 0", ContractCompilerTests.ExitCodeCheck("dotnet build", 0)))], red),
                "unclear-filter-command" => ("Fix the parser", [AmbiguityTriggerTests.Draft(AmbiguityTriggerTests.TestsPass(), ContractCompilerTests.Criterion("c-slow", "dotnet test --filter \"Category=Slow\" passes", ContractCompilerTests.ExitCodeCheck("dotnet test --filter \"Category=Slow\"", 0)))], red with { KnownTests = ["Parser.Tests.ParserTests.Parses"] }),
                "unchecked-command" => ("Fix the parser", [AmbiguityTriggerTests.Draft(AmbiguityTriggerTests.TestsPass(), new JsonObject { ["id"] = "c-total", ["description"] = "`dotnet run` prints the discount" })], red),
                "divergence" => ("Make the failing saga tests pass", [ContractCompilerTests.ValidDraft(riskClass: "high"), AmbiguityTriggerTests.Draft(AmbiguityTriggerTests.TestsPass(), ContractCompilerTests.Criterion("lint", "lint is clean", ContractCompilerTests.ExitCodeCheck("dotnet format --verify-no-changes", 0)))], red),
                _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null),
            };
        }

        private static readonly Dictionary<string, (string[] Engine, string[] Owner)> Goldens = new(StringComparer.Ordinal)
        {
            ["unchecked"] = (
                ["Criterion 'c-total' (the total shows the discount) has no executable check. Which command or file check proves it, or should it be marked prose-only for human review?"],
                ["How would you know 'the total shows the discount' is done? (a) Something you could try and the result you'd expect (recommended). (b) Leave it for you to judge when you review the change."]),
            ["already-green"] = (
                ["Every check here already passes before any work ('tests-pass'), so none of them can show the task was done. Which test fails today and passes once the work is done?"],
                ["Everything AQueen can check already works today, so nothing would show this task made a difference. What doesn't work yet? (a) Describe one thing that doesn't work yet and what it should do instead (recommended). (b) Nothing is broken: describe the new behaviour you want."]),
            ["not-tried"] = (
                ["The test run before any work could not be read (it timed out, did not start, or failed without a failing test), so nothing shows that these checks fail today ('tests-pass'), and a check that already passes cannot show the task was done. Which test fails today and passes once the work is done?"],
                ["AQueen couldn't run the project's tests before starting, so it can't tell what this task should change. What doesn't work yet? (a) Describe one thing that doesn't work yet and what it should do instead (recommended). (b) Nothing is broken: describe the new behaviour you want."]),
            ["refactor"] = (
                ["This reads as a refactor. Should the success check be that the existing tests stay green and no test file is edited?"],
                ["This reads as tidying up the code without changing what it does. Is that right? (a) Yes: nothing you can see changes, and everything that works today keeps working (recommended). (b) No: something should work differently afterwards; say what."]),
            ["endpoint"] = (
                ["The intent asks for a new endpoint, but no criterion checks it. Which command proves the endpoint exists and works?"],
                ["Your goal asks for a new endpoint. How would you know it works? (a) Describe one way you'd use the endpoint and what you'd expect to see (recommended). (b) Only that the endpoint is there; you'll check the rest when you review the change."]),
            ["new-test"] = (
                ["The intent asks for a new test, but no criterion checks it. Which command proves the test exists and works?"],
                ["Your goal asks for new tests. What should they show? (a) The behaviour you described working, for example 'SAVE10 takes 10% off the total' (recommended). (b) Only that what works today keeps working."]),
            ["budget"] = (
                ["The intent caps the time at 10 minutes, but the contract allows 5 minutes per repetition across k=4 repetitions. Is it a limit on this run, and which bound should apply?"],
                ["You mentioned 10 minutes. Is that a limit for this task? (a) Yes: stop the task if its time goes past 10 minutes (recommended). (b) No: it means something else, so use the usual limits."]),
            ["outside-folder"] = (
                [@"The intent refers to 'D:\OtherRepo\src\Parser.cs', which resolves outside this run's working dir. Which project should this run change?"],
                [@"Your goal mentions 'D:\OtherRepo\src\Parser.cs', which is outside this project's folder. Which project should this task change? (a) Only this project (recommended). (b) The other one: start the task from that project instead."]),
            ["other-project"] = (
                ["The intent names 'Billing', which belongs to the registered project 'Billing', not this run. Which project should this run change?"],
                ["Your goal mentions 'Billing', which belongs to your project 'Billing'. Which project should this task change? (a) Only this project (recommended). (b) 'Billing': start the task from that project instead."]),
            ["owner-check"] = (
                ["Criterion 'c-build' runs 'dotnet build' expecting exit 0. Only a plain 'dotnet test' run with no shell operators, expecting exit 0, can verify this contract. Which test proves it?"],
                ["Your goal names a way to check the result that AQueen can't use here. How should the result show? (a) Describe what you expect to happen, and AQueen will add new tests that show it (recommended). (b) Leave it out and judge the result yourself when you review the change."]),
            ["unclear-filter"] = (
                ["Criterion 'c-slow' filters tests with 'Category=Slow', which cannot be checked against the known tests. Which existing test does it run?"],
                ["AQueen can't tell what part of the project 'the slow parser cases pass' is about today. What should it show? (a) That the new behaviour works, shown by new tests (recommended). (b) That something that works today keeps working."]),
            ["owner-check-command"] = (
                ["Criterion 'c-build' runs 'dotnet build' expecting exit 0. Only a plain 'dotnet test' run with no shell operators, expecting exit 0, can verify this contract. Which test proves it?"],
                ["Your goal names a way to check the result that AQueen can't use here. How should the result show? (a) Describe what you expect to happen, and AQueen will add new tests that show it (recommended). (b) Leave it out and judge the result yourself when you review the change."]),
            ["unclear-filter-command"] = (
                ["Criterion 'c-slow' filters tests with 'Category=Slow', which cannot be checked against the known tests. Which existing test does it run?"],
                ["AQueen can't tell what part of the project this check is about today. What should it show? (a) That the new behaviour works, shown by new tests (recommended). (b) That something that works today keeps working."]),
            ["unchecked-command"] = (
                ["Criterion 'c-total' (`dotnet run` prints the discount) has no executable check. Which command or file check proves it, or should it be marked prose-only for human review?"],
                ["How would you know this part of the goal is done? (a) Something you could try and the result you'd expect (recommended). (b) Leave it for you to judge when you review the change."]),
            ["divergence"] = (
                ["Two drafts of this high-risk intent disagree on how success is checked ([exitCode:dotnet test:0] vs [exitCode:dotnet format --verify-no-changes:0, exitCode:dotnet test:0]). Which checks prove the task is done?"],
                ["AQueen read this goal two different ways, so it isn't clear what done looks like. What would you see working once this is done? (a) Something you could try and the result you'd expect (recommended). (b) A smaller goal, one change at a time."]),
        };

        [TestInitialize]
        public void Setup() => _root = Path.Combine(Path.GetTempPath(), $"aqueen-ab912-{Guid.NewGuid():N}");

        [TestCleanup]
        public void Cleanup()
        {
            foreach (var link in _links)
            {
                try { Directory.Delete(link); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }

            try { Directory.Delete(_root, recursive: true); } catch (DirectoryNotFoundException) { } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        private string _root;

        private string InvoiceCalcProject()
        {
            var dir = Path.Combine(_root, "invoice-calc");
            var src = Directory.CreateDirectory(Path.Combine(dir, "src", "Invoice.Calc")).FullName;
            var tests = Directory.CreateDirectory(Path.Combine(dir, "tests", "Invoice.Calc.Tests")).FullName;
            File.WriteAllText(Path.Combine(src, "Invoice.Calc.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            File.WriteAllText(Path.Combine(src, "Pricing.cs"), "public static class Pricing { }");
            File.WriteAllText(Path.Combine(src, "Better.cs"), "public static class Better { }");
            File.WriteAllText(Path.Combine(tests, "Invoice.Calc.Tests.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"MSTest\" /></ItemGroup></Project>");
            return dir;
        }

        private static JsonObject ProseDraft(params JsonObject[] others)
        {
            var criteria = new JsonArray { new JsonObject { ["id"] = "c-clear", ["description"] = "discount codes work for the shop owner", ["proseOnly"] = true } };
            foreach (var other in others)
            {
                criteria.Add(other);
            }
            return new JsonObject { ["goal"] = "Add discount codes to Invoice.Total", ["successCriteria"] = criteria };
        }

        private static ContractCompiler FeatureCompiler(FakeModelGateway gateway)
            => new(
                gateway,
                FeatureTestEditPolicyTests.PlannerWith(FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature)),
                Options.Create(new ContractCompilerOptions { MaxAttempts = 3 }),
                NullLogger<ContractCompiler>.Instance);

        // SampleProject at the start: its three tests are listed and pass.
        private static CompileContext FeatureContext()
        {
            string[] tests =
            [
                "SampleProject.Tests.CalculatorTests.Add_TwoAndThree_ReturnsFive",
                "SampleProject.Tests.CalculatorTests.Add_ZeroAndZero_ReturnsZero",
                "SampleProject.Tests.CalculatorTests.Add_NegativeOperands_SumsCorrectly",
            ];
            return new CompileContext
            {
                TaskKind = TaskKind.AddFeature,
                KnownTests = tests,
                Baseline = TestBaseline.FromRun(new Dictionary<string, int>(StringComparer.Ordinal) { ["dotnet test"] = 0 }, tests, []),
            };
        }
    }
}
