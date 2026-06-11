using System.Collections.Concurrent;
using System.Globalization;
using System.Linq;
using AQueen.App.BackgroundTasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.BackgroundTasks
{
    // AB#502: the per-run cancellation registry that threads a /control stop through
    // to the executor's run token. Pure in-memory; no DI, no async.
    [TestClass]
    public class RunCancellationRegistryTests
    {
        [TestMethod]
        public void Register_ReturnsToken_ThatCancelsOnCancel()
        {
            // Retrieve
            var registry = new RunCancellationRegistry();
            var token = registry.Register("run-1", CancellationToken.None);

            // Capture
            registry.Cancel("run-1");

            // Assert — the token handed to the run fires when the run is cancelled by id.
            Assert.IsTrue(token.IsCancellationRequested);
        }

        [TestMethod]
        public void Cancel_UnknownRun_IsNoOp()
        {
            // Retrieve
            var registry = new RunCancellationRegistry();
            var token = registry.Register("run-1", CancellationToken.None);

            // Capture — cancelling a different id must not touch run-1.
            registry.Cancel("run-absent");

            // Assert
            Assert.IsFalse(token.IsCancellationRequested, "Cancelling an unknown run must not cancel other runs.");
        }

        [TestMethod]
        public void RegisteredToken_CancelsWhenHostTokenCancels()
        {
            // Retrieve — the per-run token is linked to the host token.
            var registry = new RunCancellationRegistry();
            using var host = new CancellationTokenSource();
            var token = registry.Register("run-1", host.Token);

            // Capture — host shutdown cancels the linked per-run token.
            host.Cancel();

            // Assert
            Assert.IsTrue(token.IsCancellationRequested, "Host-token cancellation must propagate to the linked run token.");
        }

        [TestMethod]
        public void Unregister_RemovesRun_SoLaterCancelIsNoOp()
        {
            // Retrieve
            var registry = new RunCancellationRegistry();
            var token = registry.Register("run-1", CancellationToken.None);

            // Capture — the run finished and unregistered; a late stop must not throw.
            registry.Unregister("run-1");
            registry.Cancel("run-1");

            // Assert — the disposed token never observed the late cancel.
            Assert.IsFalse(token.IsCancellationRequested, "Cancel after Unregister must be a no-op on the removed run.");
        }

        [TestMethod]
        public void Unregister_Twice_IsSafe()
        {
            // Retrieve
            var registry = new RunCancellationRegistry();
            registry.Register("run-1", CancellationToken.None);

            // Capture — a double unregister (e.g. finally + a defensive caller) must not throw.
            registry.Unregister("run-1");
            registry.Unregister("run-1");

            // Assert — reaching here without an exception is the assertion; a subsequent
            // cancel on the gone run is still a no-op.
            registry.Cancel("run-1");
        }

        [TestMethod]
        public void ReRegister_SameId_RepointsToNewToken()
        {
            // Retrieve — a re-queued run registers again under the same id.
            var registry = new RunCancellationRegistry();
            var first = registry.Register("run-1", CancellationToken.None);
            var second = registry.Register("run-1", CancellationToken.None);

            // Capture
            registry.Cancel("run-1");

            // Assert — cancel hits the current registration; the stale one was dropped.
            Assert.IsTrue(second.IsCancellationRequested, "Cancel must target the latest registration.");
            Assert.IsFalse(first.IsCancellationRequested, "The superseded registration must no longer be cancellable by id.");
        }

        [TestMethod]
        public async Task Cancel_RacingUnregister_NeverThrows()
        {
            // The live race the ObjectDisposedException guard exists for: a /control stop
            // (Cancel) and the run's finally (Unregister -> Dispose) hit the same id at the
            // same instant. Without the guard, Cancel can hit a just-disposed CTS and throw.
            var registry = new RunCancellationRegistry();
            var failures = new ConcurrentBag<Exception>();

            for (var i = 0; i < 2000; i++)
            {
                var id = "run-" + i.ToString(CultureInfo.InvariantCulture);
                registry.Register(id, CancellationToken.None);

                var cancel = Task.Run(() =>
                {
                    try { registry.Cancel(id); }
                    catch (Exception ex) { failures.Add(ex); }
                });
                var unregister = Task.Run(() =>
                {
                    try { registry.Unregister(id); }
                    catch (Exception ex) { failures.Add(ex); }
                });
                await Task.WhenAll(cancel, unregister).ConfigureAwait(false);
            }

            Assert.AreEqual(
                0,
                failures.Count,
                "Cancel racing Unregister must never throw: "
                    + string.Join("; ", failures.Select(e => e.GetType().Name)));
        }
    }
}
