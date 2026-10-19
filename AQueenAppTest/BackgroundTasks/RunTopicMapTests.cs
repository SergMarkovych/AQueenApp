using AQueen.App.BackgroundTasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.BackgroundTasks
{
    // AB#453: the in-memory, bidirectional run<->topic correlation backing tier-1
    // answer routing. Pure synchronous memory ops — no DI, no async.
    [TestClass]
    public class RunTopicMapTests
    {
        [TestMethod]
        public void Set_ThenGet_RoundTripsBothDirections()
        {
            // Retrieve
            var map = new RunTopicMap();

            // Capture
            map.Set("run-1", "chat", 42);

            // Assert — forward and reverse both resolve.
            Assert.AreEqual(42, map.GetThreadId("run-1"));
            Assert.AreEqual("run-1", map.GetRunId("chat", 42));
        }

        // AB#806: Telegram thread ids are chat-local, so the reverse key is (channel, thread).
        [TestMethod]
        public void SameThreadIdInTwoChannels_ResolvesEachToItsOwnRun()
        {
            // Retrieve
            var map = new RunTopicMap();

            // Capture
            map.Set("run-a", "project-a", 42);
            map.Set("run-b", "project-b", 42);

            // Assert — neither overwrote the other; an unknown channel resolves nothing.
            Assert.AreEqual("run-a", map.GetRunId("project-a", 42));
            Assert.AreEqual("run-b", map.GetRunId("project-b", 42));
            Assert.IsNull(map.GetRunId("project-c", 42));
        }

        [TestMethod]
        public void GetThreadId_UnknownRun_ReturnsNull()
        {
            // Retrieve
            var map = new RunTopicMap();

            // Capture + Assert
            Assert.IsNull(map.GetThreadId("never-set"));
        }

        [TestMethod]
        public void GetRunId_UnknownThread_ReturnsNull()
        {
            // Retrieve
            var map = new RunTopicMap();

            // Capture + Assert
            Assert.IsNull(map.GetRunId("chat", 999));
        }

        [TestMethod]
        public void Remove_ClearsBothDirections()
        {
            // Retrieve
            var map = new RunTopicMap();
            map.Set("run-1", "chat", 42);

            // Capture
            map.Remove("run-1");

            // Assert — neither direction resolves after removal.
            Assert.IsNull(map.GetThreadId("run-1"), "Forward direction must be cleared.");
            Assert.IsNull(map.GetRunId("chat", 42), "Reverse direction must be cleared.");
        }

        [TestMethod]
        public void Remove_UnknownRun_IsNoOp()
        {
            // Retrieve
            var map = new RunTopicMap();
            map.Set("run-keep", "chat", 7);

            // Capture — removing an absent run must not disturb existing entries.
            map.Remove("run-absent");

            // Assert
            Assert.AreEqual(7, map.GetThreadId("run-keep"));
            Assert.AreEqual("run-keep", map.GetRunId("chat", 7));
        }

        [TestMethod]
        public void Set_OverwriteRunWithNewThread_RepointsForwardAndReverse()
        {
            // Retrieve — a run that re-registers under a different thread id.
            var map = new RunTopicMap();
            map.Set("run-1", "chat", 10);

            // Capture
            map.Set("run-1", "chat", 20);

            // Assert — the run now resolves to the new thread, and the new reverse entry
            // resolves back to the run.
            Assert.AreEqual(20, map.GetThreadId("run-1"));
            Assert.AreEqual("run-1", map.GetRunId("chat", 20));
        }

        // AB#502: re-Set to a new thread must drop the stale reverse entry so the
        // thread->run dict can't accumulate orphans that mis-route a later /answer.
        [TestMethod]
        public void Set_OverwriteRunWithNewThread_RemovesStaleReverseEntry()
        {
            // Retrieve
            var map = new RunTopicMap();
            map.Set("run-1", "chat", 10);

            // Capture — re-point run-1 at a different thread.
            map.Set("run-1", "chat", 20);

            // Assert — the OLD thread no longer resolves to the run (no orphan reverse entry).
            Assert.IsNull(map.GetRunId("chat", 10), "The stale reverse entry for the old thread must be removed.");
        }
    }
}
