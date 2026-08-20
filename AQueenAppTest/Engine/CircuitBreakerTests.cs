using System;
using AQueen.App.Engine.ModelGateway;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // CircuitBreaker (AB#755) opens after N consecutive failures, rejects fast while
    // open, probes once after a cooldown, and closes/re-opens on the probe outcome.
    // Time is driven by a non-ticking TestClock so every transition is deterministic.
    [TestClass]
    public class CircuitBreakerTests
    {
        private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        private static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(60);

        [TestMethod]
        public void Opens_AfterThresholdConsecutiveFailures()
        {
            var clock = new TestClock(Start);
            var sut = new CircuitBreaker(failureThreshold: 3, cooldown: Cooldown, clock: clock);

            sut.RecordFailure();
            sut.RecordFailure();
            Assert.AreEqual(CircuitState.Closed, sut.State);
            Assert.IsTrue(sut.TryAcquire(), "still closed after 2 of 3 failures");

            sut.RecordFailure();

            Assert.AreEqual(CircuitState.Open, sut.State);
        }

        [TestMethod]
        public void RejectsFast_WhileOpen_WithinCooldown()
        {
            var clock = new TestClock(Start);
            var sut = new CircuitBreaker(failureThreshold: 1, cooldown: Cooldown, clock: clock);

            sut.RecordFailure();
            Assert.AreEqual(CircuitState.Open, sut.State);

            clock.Advance(TimeSpan.FromSeconds(59));

            Assert.IsFalse(sut.TryAcquire(), "cooldown not elapsed => no call permitted");
            Assert.AreEqual(CircuitState.Open, sut.State);
        }

        [TestMethod]
        public void Probes_AfterCooldown_ThenClosesOnSuccessfulProbe()
        {
            var clock = new TestClock(Start);
            var sut = new CircuitBreaker(failureThreshold: 1, cooldown: Cooldown, clock: clock);

            sut.RecordFailure();
            clock.Advance(Cooldown);

            Assert.IsTrue(sut.TryAcquire(), "cooldown elapsed => one probe admitted");
            Assert.AreEqual(CircuitState.HalfOpen, sut.State);

            sut.RecordSuccess();

            Assert.AreEqual(CircuitState.Closed, sut.State);
            Assert.IsTrue(sut.TryAcquire(), "closed again after successful probe");
        }

        [TestMethod]
        public void Reopens_OnFailedProbe_AndResetsCooldown()
        {
            var clock = new TestClock(Start);
            var sut = new CircuitBreaker(failureThreshold: 1, cooldown: Cooldown, clock: clock);

            sut.RecordFailure();
            clock.Advance(Cooldown);
            Assert.IsTrue(sut.TryAcquire());
            Assert.AreEqual(CircuitState.HalfOpen, sut.State);

            sut.RecordFailure();

            Assert.AreEqual(CircuitState.Open, sut.State);
            Assert.IsFalse(sut.TryAcquire(), "cooldown restarts from the failed probe");

            clock.Advance(Cooldown);
            Assert.IsTrue(sut.TryAcquire(), "probe admitted again after the new cooldown");
            Assert.AreEqual(CircuitState.HalfOpen, sut.State);
        }

        [TestMethod]
        public void AdmitsOnlyOneProbe_WhileHalfOpen()
        {
            var clock = new TestClock(Start);
            var sut = new CircuitBreaker(failureThreshold: 1, cooldown: Cooldown, clock: clock);

            sut.RecordFailure();
            clock.Advance(Cooldown);

            Assert.IsTrue(sut.TryAcquire(), "first probe admitted");
            Assert.IsFalse(sut.TryAcquire(), "second concurrent probe rejected while one is in flight");
        }

        [TestMethod]
        public void Success_ResetsConsecutiveFailureCount()
        {
            var clock = new TestClock(Start);
            var sut = new CircuitBreaker(failureThreshold: 3, cooldown: Cooldown, clock: clock);

            sut.RecordFailure();
            sut.RecordFailure();
            sut.RecordSuccess();
            sut.RecordFailure();
            sut.RecordFailure();

            Assert.AreEqual(CircuitState.Closed, sut.State);

            sut.RecordFailure();

            Assert.AreEqual(CircuitState.Open, sut.State);
        }

        private sealed class TestClock : TimeProvider
        {
            private DateTimeOffset _now;

            public TestClock(DateTimeOffset start) => _now = start;

            public void Advance(TimeSpan by) => _now += by;

            public override DateTimeOffset GetUtcNow() => _now;
        }
    }
}
