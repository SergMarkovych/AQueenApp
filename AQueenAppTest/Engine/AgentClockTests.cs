using AQueen.App.Engine.Ants.Ide;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#837: AgentClock charges wall time between laps minus owner waits.
    [TestClass]
    public class AgentClockTests
    {
        private static readonly DateTimeOffset Start = new(2026, 10, 20, 9, 0, 0, TimeSpan.Zero);

        [TestMethod]
        public void Lap_WithoutWaits_ChargesTheWallTimeBetweenLaps()
        {
            // Retrieve
            var time = new ManualClock(Start);
            var clock = new AgentClock(time);

            // Capture
            clock.Lap();
            time.Advance(TimeSpan.FromSeconds(40));
            clock.Lap();
            time.Advance(TimeSpan.FromSeconds(20));
            clock.Lap();

            // Assert
            Assert.AreEqual(TimeSpan.FromMinutes(1), clock.Elapsed);
        }

        [TestMethod]
        public void TwoWaitsInOneLap_BothExcluded()
        {
            // Retrieve
            var time = new ManualClock(Start);
            var clock = new AgentClock(time);
            clock.Lap();

            // Capture
            time.Advance(TimeSpan.FromSeconds(10));
            clock.PauseForOwner();
            time.Advance(TimeSpan.FromMinutes(3));
            var first = clock.ResumeFromOwner();
            time.Advance(TimeSpan.FromSeconds(5));
            clock.PauseForOwner();
            time.Advance(TimeSpan.FromMinutes(4));
            var second = clock.ResumeFromOwner();
            clock.Lap();

            // Assert
            Assert.AreEqual(TimeSpan.FromMinutes(3), first);
            Assert.AreEqual(TimeSpan.FromMinutes(4), second);
            Assert.AreEqual(TimeSpan.FromSeconds(15), clock.Elapsed, "Only the agent's 15 seconds count; both waits are excluded.");
        }

        [TestMethod]
        public void WaitsInSeparateLaps_EachExcludedOnce()
        {
            // Retrieve
            var time = new ManualClock(Start);
            var clock = new AgentClock(time);
            clock.Lap();

            // Capture
            time.Advance(TimeSpan.FromSeconds(30));
            clock.PauseForOwner();
            time.Advance(TimeSpan.FromMinutes(6));
            clock.ResumeFromOwner();
            clock.Lap();
            time.Advance(TimeSpan.FromSeconds(30));
            clock.PauseForOwner();
            time.Advance(TimeSpan.FromMinutes(6));
            clock.ResumeFromOwner();
            clock.Lap();

            // Assert
            Assert.AreEqual(TimeSpan.FromMinutes(1), clock.Elapsed);
        }

        [TestMethod]
        public void Restore_ReplacesTheAccumulatedTime_AndLaterLapsAddToIt()
        {
            // Retrieve
            var time = new ManualClock(Start);
            var clock = new AgentClock(time);
            clock.Lap();

            // Capture
            clock.Restore(TimeSpan.FromMinutes(2));
            time.Advance(TimeSpan.FromSeconds(30));
            clock.Lap();

            // Assert
            Assert.AreEqual(TimeSpan.FromSeconds(150), clock.Elapsed);
        }

        [TestMethod]
        public void ResumeWithoutPause_Throws()
        {
            // Retrieve
            var clock = new AgentClock(new ManualClock(Start));

            // Capture + Assert
            Assert.ThrowsExactly<InvalidOperationException>(() => clock.ResumeFromOwner());
        }

        private sealed class ManualClock(DateTimeOffset start) : TimeProvider
        {
            private DateTimeOffset _now = start;

            public void Advance(TimeSpan by) => _now += by;

            public override DateTimeOffset GetUtcNow() => _now;
        }
    }
}
