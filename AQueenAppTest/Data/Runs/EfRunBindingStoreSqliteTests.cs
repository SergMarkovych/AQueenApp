using AQueen.App.Data.Runs;
using AQueen.Tests.TestBase;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Data.Runs
{
    // ADR-0021 D1: the binding store over real SQLite.
    [TestClass]
    public class EfRunBindingStoreSqliteTests : SqliteIntegrationTestBase
    {
        private const string RunId = "01HV0M5W2K7Z3PXY7ZB9C0NTR1";

        [TestMethod]
        public void Bind_NullChannel_IsStoredAsEmpty_WithNoTopic()
        {
            // Arrange
            var store = new EfRunBindingStore(Factory, TimeProvider.System);

            // Act
            store.Bind(RunId, null);

            // Assert
            var binding = store.Get(RunId);
            Assert.AreEqual(string.Empty, binding.ChannelId);
            Assert.IsNull(binding.ThreadId);
            Assert.IsNull(binding.CompletionNotifiedAt);
        }

        [TestMethod]
        public void Bind_Twice_ReplacesTheChannel_AndKeepsTheTopic()
        {
            // Arrange
            var store = new EfRunBindingStore(Factory, TimeProvider.System);
            store.Bind(RunId, "a");
            store.SetTopic(RunId, 9);

            // Act
            store.Bind(RunId, "b");

            // Assert
            var binding = store.Get(RunId);
            Assert.AreEqual("b", binding.ChannelId);
            Assert.AreEqual(9, binding.ThreadId);
        }

        [TestMethod]
        public void MarkCompletionNotified_RecordsOnce_AndLeavesTheAwaitingSet()
        {
            // Arrange
            var store = new EfRunBindingStore(Factory, TimeProvider.System);
            store.Bind(RunId, "a");
            store.Bind("01HV0M5W2K7Z3PXY7ZB9C0NTR2", "a");

            // Act
            var first = store.MarkCompletionNotified(RunId);
            var second = store.MarkCompletionNotified(RunId);

            // Assert
            Assert.IsTrue(first);
            Assert.IsFalse(second, "a notice is recorded once");
            CollectionAssert.AreEqual(
                new[] { "01HV0M5W2K7Z3PXY7ZB9C0NTR2" },
                store.GetAwaitingCompletionNotice().Select(b => b.RunId).ToList());
        }

        [TestMethod]
        public void Writes_ToAnUnboundRun_AreNoOps()
        {
            // Arrange
            var store = new EfRunBindingStore(Factory, TimeProvider.System);

            // Act
            store.SetTopic(RunId, 9);
            store.MarkTopicClosed(RunId);
            var notified = store.MarkCompletionNotified(RunId);

            // Assert
            Assert.IsFalse(notified);
            Assert.IsNull(store.Get(RunId));
        }
    }
}
