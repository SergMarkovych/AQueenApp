using AQueen.App.Engine.Ants.Browser;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // docs/04-v0-plan.md §7 mandates that Browser Ant exists as an IExecutionAnt
    // implementation and that its RunAsync throws NotImplementedException.
    [TestClass]
    public class BrowserAntTests
    {
        [TestMethod]
        public async Task RunAsync_ThrowsNotImplementedException()
        {
            var ant = new BrowserAnt();

            // A contract built by the real Planner; the path is never read because
            // RunAsync throws before touching it.
            var workingDir = Path.Combine(Path.GetTempPath(), $"aqueen-browser-{Guid.NewGuid():N}");
            Directory.CreateDirectory(workingDir);
            try
            {
                var contract = ContractFactory.IdeContract(workingDir);
                await Assert.ThrowsExactlyAsync<NotImplementedException>(
                    () => ant.RunAsync(contract, null, CancellationToken.None)).ConfigureAwait(false);
            }
            finally
            {
                try { Directory.Delete(workingDir, recursive: true); } catch (IOException) { }
            }
        }
    }
}
