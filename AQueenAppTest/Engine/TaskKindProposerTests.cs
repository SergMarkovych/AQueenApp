using AQueen.App.Engine.Deliberation;
using AQueen.Types.Configurations;
using AQueen.Types.Enums;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // ADR-0025 D2 (AB#913): the kind table, first match wins, each rule with its exact reason.
    [TestClass]
    public class TaskKindProposerTests
    {
        private const string RedTest = "Shop.Tests.RoundingTests.Cents_RoundsHalfAwayFromZero(1.005)";

        private static readonly TaskKindProposer Proposer = new(Options.Create(new ContractCompilerOptions()));

        [TestMethod]
        [DataRow("Add discount codes", DisplayName = "a feature goal")]
        [DataRow("Refactor the invoice code", DisplayName = "a refactor goal")]
        [DataRow("Fix the failing rounding test", DisplayName = "a bug goal")]
        public void EmptyFolder_IsNotYet_WhateverTheGoal(string intent)
        {
            // Act
            var proposal = Proposer.Propose(intent, Facts(folderEmpty: true, red: [RedTest]));

            // Assert
            Assert.AreEqual(new TaskKindProposal(null, "This folder is empty. Starting a new app here isn't available yet.", NotYet: true), proposal);
        }

        [TestMethod]
        [DataRow("Refactor the invoice calculation", DisplayName = "refactor")]
        [DataRow("Restructure Invoice.Total into smaller methods", DisplayName = "restructure")]
        [DataRow("Split the parser up with no behaviour change", DisplayName = "no behaviour change")]
        [DataRow("Clean up the invoice code", DisplayName = "clean up")]
        [DataRow("A clean-up of the parser", DisplayName = "clean-up")]
        [DataRow("Parser CLEANUP please", DisplayName = "cleanup, any case")]
        public void RefactorTerms_AreCleanUpCode(string intent)
        {
            // Act
            var proposal = Proposer.Propose(intent, Facts());

            // Assert
            Assert.AreEqual(new TaskKindProposal(TaskKind.Refactor, "Clean up code: the goal asks to change how the code is written, not what it does.", NotYet: false), proposal);
        }

        // The refactor terms are the compiler's configured list, not a copy.
        [TestMethod]
        public void RefactorTerms_ComeFromTheConfiguredDeliverables()
        {
            // Arrange
            var options = new ContractCompilerOptions
            {
                Deliverables = [new DeliverableRule { Name = "refactor", Kind = DeliverableKind.Refactor, IntentTerms = ["reshape"] }],
            };
            var proposer = new TaskKindProposer(Options.Create(options));

            // Act
            var configured = proposer.Propose("Reshape the parser", Facts());
            var defaultTerm = proposer.Propose("Refactor the parser", Facts());

            // Assert
            Assert.AreEqual(TaskKind.Refactor, configured.Kind);
            Assert.AreEqual(TaskKind.AddFeature, defaultTerm.Kind);
        }

        [TestMethod]
        [DataRow("Fix the rounding", DisplayName = "fix")]
        [DataRow("The failing cents check", DisplayName = "failing")]
        [DataRow("Cents fails on halves", DisplayName = "fails")]
        [DataRow("Rounding is broken", DisplayName = "broken")]
        [DataRow("There's a bug when dividing by zero", DisplayName = "bug")]
        [DataRow("Two bugs in the totals", DisplayName = "bugs")]
        [DataRow("Make roundingtests pass", DisplayName = "the class name, any case")]
        [DataRow("Cents_RoundsHalfAwayFromZero should hold", DisplayName = "the method name")]
        public void RedTests_AndAGoalAboutThem_AreFixABug(string intent)
        {
            // Act
            var proposal = Proposer.Propose(intent, Facts(red: [RedTest, "Shop.Tests.RoundingTests.Other"]));

            // Assert
            Assert.AreEqual(new TaskKindProposal(TaskKind.FixBug, "Fix a bug: 2 test(s) fail today and the goal is about them.", NotYet: false), proposal);
        }

        [TestMethod]
        public void GreenTests_ABugGoal_IsStillAddAFeature()
        {
            // Act
            var proposal = Proposer.Propose("Fix the rounding", Facts());

            // Assert
            Assert.AreEqual(new TaskKindProposal(TaskKind.AddFeature, "Add a feature: your tests pass today and the goal asks for something new.", NotYet: false), proposal);
        }

        // A red baseline the goal is about outranks the refactor terms.
        [TestMethod]
        [DataRow("Refactor the code the failing test covers", DisplayName = "a refactor goal naming a failing test")]
        [DataRow("Clean up RoundingTests", DisplayName = "a clean-up goal naming the red class")]
        public void RedTests_AndARefactorGoalAboutThem_AreFixABug(string intent)
        {
            // Act
            var proposal = Proposer.Propose(intent, Facts(red: [RedTest]));

            // Assert
            Assert.AreEqual(TaskKind.FixBug, proposal.Kind);
        }

        [TestMethod]
        [DataRow("Add discount codes SAVE10 and SAVE25", DisplayName = "a new behaviour")]
        [DataRow("Fixes for the invoice totals", DisplayName = "fixes is not the word fix")]
        [DataRow("Add debug logging to the totals", DisplayName = "debug is not the word bug")]
        [DataRow("Refactor the invoice code", DisplayName = "a refactor goal while tests fail")]
        [DataRow("Clean up the invoice code", DisplayName = "a clean-up goal while tests fail")]
        [DataRow("Make the header red", DisplayName = "red is no trigger")]
        [DataRow("Add a total line to the invoice", DisplayName = "a red method name under 4 letters")]
        [DataRow("Add rounding to the totals", DisplayName = "part of a red class name")]
        public void RedTests_AndAGoalAboutSomethingElse_AreAddAFeature_LeavingThemAsTheyAre(string intent)
        {
            // Act
            var proposal = Proposer.Propose(intent, Facts(red: [RedTest, "Shop.Tests.CalcTests.Add"]));

            // Assert
            Assert.AreEqual(new TaskKindProposal(TaskKind.AddFeature, "Add a feature: the goal asks for something new; 2 test(s) that already fail are left as they are.", NotYet: false), proposal);
        }

        [TestMethod]
        public void NonEmptyFolderWithoutADotNetProject_GetsNoKind()
        {
            // Act
            var proposal = Proposer.Propose("Refactor the parser", new TaskKindFacts(FolderEmpty: false, HasDotNetProject: false, [RedTest], BaselineUnavailable: true));

            // Assert
            Assert.AreEqual(new TaskKindProposal(null, "This folder has no .NET project, so AQueen can't tell what kind of task this is.", NotYet: false), proposal);
        }

        [TestMethod]
        public void BaselineUnavailable_IsAddAFeature_WithoutSayingTheTestsPass()
        {
            // Act
            var proposal = Proposer.Propose("Add discount codes", Facts(baselineUnavailable: true));

            // Assert
            Assert.AreEqual(new TaskKindProposal(TaskKind.AddFeature, "Add a feature: the goal asks for something new.", NotYet: false), proposal);
        }

        private static TaskKindFacts Facts(bool folderEmpty = false, string[] red = null, bool baselineUnavailable = false)
            => new(folderEmpty, HasDotNetProject: !folderEmpty, red ?? [], baselineUnavailable);
    }
}
