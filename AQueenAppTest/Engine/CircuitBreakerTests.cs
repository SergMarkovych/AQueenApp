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
        private const BreakerAdmission Closed = BreakerAdmission.Admitted;

        [TestMethod]
        public void Opens_AfterThresholdConsecutiveFailures()
        {
            var clock = new TestClock(Start);
            var sut = new CircuitBreaker(failureThreshold: 3, cooldown: Cooldown, clock: clock);

            sut.RecordFailure(Closed);
            sut.RecordFailure(Closed);
            Assert.AreEqual(CircuitState.Closed, sut.State);
            Assert.AreEqual(BreakerAdmission.Admitted, sut.TryAcquire(), "still closed after 2 of 3 failures");

            sut.RecordFailure(Closed);

            Assert.AreEqual(CircuitState.Open, sut.State);
        }

        [TestMethod]
        public void RejectsFast_WhileOpen_WithinCooldown()
        {
            var clock = new TestClock(Start);
            var sut = new CircuitBreaker(failureThreshold: 1, cooldown: Cooldown, clock: clock);

            sut.RecordFailure(Closed);
            Assert.AreEqual(CircuitState.Open, sut.State);

            clock.Advance(TimeSpan.FromSeconds(59));

            Assert.AreEqual(BreakerAdmission.Rejected, sut.TryAcquire(), "cooldown not elapsed => no call permitted");
            Assert.AreEqual(CircuitState.Open, sut.State);
        }

        [TestMethod]
        public void Probes_AfterCooldown_ThenClosesOnSuccessfulProbe()
        {
            var clock = new TestClock(Start);
            var sut = new CircuitBreaker(failureThreshold: 1, cooldown: Cooldown, clock: clock);

            sut.RecordFailure(Closed);
            clock.Advance(Cooldown);

            var probe = sut.TryAcquire();
            Assert.AreEqual(BreakerAdmission.AdmittedAsProbe, probe, "cooldown elapsed => one probe admitted");
            Assert.AreEqual(CircuitState.HalfOpen, sut.State);

            sut.RecordSuccess(probe);

            Assert.AreEqual(CircuitState.Closed, sut.State);
            Assert.AreEqual(BreakerAdmission.Admitted, sut.TryAcquire(), "closed again after successful probe");
        }

        [TestMethod]
        public void Reopens_OnFailedProbe_AndResetsCooldown()
        {
            var clock = new TestClock(Start);
            var sut = new CircuitBreaker(failureThreshold: 1, cooldown: Cooldown, clock: clock);

            sut.RecordFailure(Closed);
            clock.Advance(Cooldown);
            var probe = sut.TryAcquire();
            Assert.AreEqual(BreakerAdmission.AdmittedAsProbe, probe);
            Assert.AreEqual(CircuitState.HalfOpen, sut.State);

            sut.RecordFailure(probe);

            Assert.AreEqual(CircuitState.Open, sut.State);
            Assert.AreEqual(BreakerAdmission.Rejected, sut.TryAcquire(), "cooldown restarts from the failed probe");

            clock.Advance(Cooldown);
            Assert.AreEqual(BreakerAdmission.AdmittedAsProbe, sut.TryAcquire(), "probe admitted again after the new cooldown");
            Assert.AreEqual(CircuitState.HalfOpen, sut.State);
        }

        [TestMethod]
        public void AdmitsOnlyOneProbe_WhileHalfOpen()
        {
            var clock = new TestClock(Start);
            var sut = new CircuitBreaker(failureThreshold: 1, cooldown: Cooldown, clock: clock);

            sut.RecordFailure(Closed);
            clock.Advance(Cooldown);

            Assert.AreEqual(BreakerAdmission.AdmittedAsProbe, sut.TryAcquire(), "first probe admitted");
            Assert.AreEqual(BreakerAdmission.Rejected, sut.TryAcquire(), "second concurrent probe rejected while one is in flight");
        }

        [TestMethod]
        public void StaleClosedAdmissionAbandon_DoesNotReleaseInFlightProbe()
        {
            var clock = new TestClock(Start);
            var sut = new CircuitBreaker(failureThreshold: 1, cooldown: Cooldown, clock: clock);

            var a = sut.TryAcquire();
            Assert.AreEqual(BreakerAdmission.Admitted, a, "A admitted while closed");
            sut.RecordFailure(Closed);
            clock.Advance(Cooldown);
            Assert.AreEqual(BreakerAdmission.AdmittedAsProbe, sut.TryAcquire(), "C admitted as the half-open probe");

            sut.AbandonProbe(a);

            Assert.AreEqual(BreakerAdmission.Rejected, sut.TryAcquire(), "D must be rejected while C is in flight");
            Assert.AreEqual(CircuitState.HalfOpen, sut.State);
        }

        [TestMethod]
        public void StaleClosedAdmissionSuccess_DoesNotResolveInFlightProbe()
        {
            var clock = new TestClock(Start);
            var sut = new CircuitBreaker(failureThreshold: 1, cooldown: Cooldown, clock: clock);

            var a = sut.TryAcquire();
            sut.RecordFailure(Closed);
            clock.Advance(Cooldown);
            var c = sut.TryAcquire();
            Assert.AreEqual(BreakerAdmission.AdmittedAsProbe, c);

            sut.RecordSuccess(a);

            Assert.AreEqual(CircuitState.HalfOpen, sut.State);
            Assert.AreEqual(BreakerAdmission.Rejected, sut.TryAcquire(), "D must be rejected while C is in flight");

            sut.RecordFailure(c);

            Assert.AreEqual(CircuitState.Open, sut.State, "the probe owner's outcome still governs");
        }

        [TestMethod]
        public void StaleClosedAdmissionFailure_DoesNotResolveInFlightProbe()
        {
            var clock = new TestClock(Start);
            var sut = new CircuitBreaker(failureThreshold: 1, cooldown: Cooldown, clock: clock);

            var a = sut.TryAcquire();
            sut.RecordFailure(Closed);
            clock.Advance(Cooldown);
            var c = sut.TryAcquire();
            Assert.AreEqual(BreakerAdmission.AdmittedAsProbe, c);

            sut.RecordFailure(a);

            Assert.AreEqual(CircuitState.HalfOpen, sut.State);
            Assert.AreEqual(BreakerAdmission.Rejected, sut.TryAcquire(), "D must be rejected while C is in flight");

            sut.RecordSuccess(c);

            Assert.AreEqual(CircuitState.Closed, sut.State, "the probe owner's outcome still governs");
        }

        [TestMethod]
        public void ProbeOwnerAbandon_RevertsToOpen_KeepingOriginalCooldown()
        {
            var clock = new TestClock(Start);
            var sut = new CircuitBreaker(failureThreshold: 1, cooldown: Cooldown, clock: clock);

            sut.RecordFailure(Closed);
            clock.Advance(Cooldown);
            var c = sut.TryAcquire();

            sut.AbandonProbe(c);

            Assert.AreEqual(CircuitState.Open, sut.State);
            Assert.AreEqual(BreakerAdmission.AdmittedAsProbe, sut.TryAcquire(), "original cooldown already elapsed => next probe admitted");
        }

        [TestMethod]
        public void Success_ResetsConsecutiveFailureCount()
        {
            var clock = new TestClock(Start);
            var sut = new CircuitBreaker(failureThreshold: 3, cooldown: Cooldown, clock: clock);

            sut.RecordFailure(Closed);
            sut.RecordFailure(Closed);
            sut.RecordSuccess(Closed);
            sut.RecordFailure(Closed);
            sut.RecordFailure(Closed);

            Assert.AreEqual(CircuitState.Closed, sut.State);

            sut.RecordFailure(Closed);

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
