using AQueen.App.Business.SystemModel;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Business.SystemModel
{
    // AB#839: the host start time is read from the clock once, when the singleton is built,
    // so every later read reports the same moment however much time has passed.
    [TestClass]
    public class HostStartTimeTests
    {
        [TestMethod]
        public void StartedAt_IsTheClockAtConstruction_AndDoesNotMove()
        {
            // Arrange
            var clock = new ManualClock(DateTimeOffset.Parse("2026-10-20T08:30:00Z"));
            var start = new HostStartTime(clock);

            // Act
            clock.Now = clock.Now.AddHours(3);
            var startedAt = start.StartedAt;

            // Assert
            Assert.AreEqual(DateTimeOffset.Parse("2026-10-20T08:30:00Z"), startedAt);
        }

        private sealed class ManualClock(DateTimeOffset now) : TimeProvider
        {
            public DateTimeOffset Now { get; set; } = now;

            public override DateTimeOffset GetUtcNow() => Now;
        }
    }
}
