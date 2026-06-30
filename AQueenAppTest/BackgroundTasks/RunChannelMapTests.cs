using AQueen.App.BackgroundTasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.BackgroundTasks
{
    // AB#729: the run->channel registry binds an AQueen run id to the Comms channel it
    // was started from, so every outbound site can recover the run's channel. Pure
    // in-memory; these prove the round-trip and the back-compat fallback semantics
    // (null for unknown / blank, drop on Remove).
    [TestClass]
    public class RunChannelMapTests
    {
        [TestMethod]
        public void Set_ThenGet_RoundTripsTheChannel()
        {
            var map = new RunChannelMap();

            map.Set("AQUEEN-RUN-1", "comms");

            Assert.AreEqual("comms", map.Get("AQUEEN-RUN-1"));
        }

        [TestMethod]
        public void Get_UnknownRun_ReturnsNull()
        {
            var map = new RunChannelMap();

            Assert.IsNull(map.Get("never-set"), "An unmapped run must return null so callers fall back.");
        }

        [TestMethod]
        public void Set_BlankChannel_IsIgnored_SoGetFallsBack()
        {
            var map = new RunChannelMap();

            map.Set("AQUEEN-RUN-1", "");
            map.Set("AQUEEN-RUN-2", null);

            Assert.IsNull(map.Get("AQUEEN-RUN-1"), "A blank channel must not be stored.");
            Assert.IsNull(map.Get("AQUEEN-RUN-2"), "A null channel must not be stored.");
        }

        [TestMethod]
        public void Set_BlankRunId_IsIgnored()
        {
            var map = new RunChannelMap();

            map.Set("", "comms");

            Assert.IsNull(map.Get(""));
        }

        [TestMethod]
        public void Remove_DropsTheBinding()
        {
            var map = new RunChannelMap();
            map.Set("AQUEEN-RUN-1", "aqueen");

            map.Remove("AQUEEN-RUN-1");

            Assert.IsNull(map.Get("AQUEEN-RUN-1"), "After Remove the run must resolve to null.");
        }

        [TestMethod]
        public void Set_Rebind_LastWriteWins()
        {
            var map = new RunChannelMap();

            map.Set("AQUEEN-RUN-1", "comms");
            map.Set("AQUEEN-RUN-1", "aqueen");

            Assert.AreEqual("aqueen", map.Get("AQUEEN-RUN-1"));
        }
    }
}
