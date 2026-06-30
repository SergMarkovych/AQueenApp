using AQueen.App.BackgroundTasks;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.BackgroundTasks
{
    // AB#555: the dispatcher must fail loud on a RunMode it does not implement
    // (e.g. a future naked value, AB#527) BEFORE resolving or running any
    // orchestrator — never a silent governed fallback. The unsupported arm throws
    // ahead of any service resolution, so an empty provider proves it.
    [TestClass]
    public class RunModeDispatcherTests
    {
        [TestMethod]
        public async Task DispatchAsync_UnsupportedMode_ThrowsNotSupportedBeforeResolving()
        {
            var dispatcher = new RunModeDispatcher(NullLogger<RunModeDispatcher>.Instance);
            using var provider = new ServiceCollection().BuildServiceProvider();
            const RunMode naked = (RunMode)999;

            var ex = await Assert.ThrowsExactlyAsync<NotSupportedException>(
                () => dispatcher.DispatchAsync(
                    naked, Ulid.New(), "goal", "wd", domain: null,
                    scope: provider, ct: CancellationToken.None)).ConfigureAwait(false);

            StringAssert.Contains(ex.Message, "AB#527",
                "The fail-loud message must point at the deferred naked path so it is not mistaken for a bug.");
        }
    }
}
