using AQueen.App.Business.Run;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Business.Run
{
    // ADR-0025 Ship: run starts share a folder; a Keep / Discard excludes them and each other.
    [TestClass]
    public class ShipFolderGateTests
    {
        private static readonly string Folder = Path.Combine(Path.GetTempPath(), "aqueen-gate-folder");

        [TestMethod]
        public void StartHolds_DoNotExcludeEachOther()
        {
            // Arrange
            var gate = new ShipFolderGate();
            using var first = gate.TryEnterStart(Folder);

            // Act
            using var second = gate.TryEnterStart(Folder);

            // Assert
            Assert.IsNotNull(first);
            Assert.IsNotNull(second);
        }

        [TestMethod]
        public async Task Ship_RefusesStarts_UntilItIsReleased()
        {
            // Arrange
            var gate = new ShipFolderGate();
            var ship = await gate.EnterAsync(Folder, CancellationToken.None);

            // Act
            var during = gate.TryEnterStart(Folder);
            ship.Dispose();
            using var after = gate.TryEnterStart(Folder);

            // Assert
            Assert.IsNull(during);
            Assert.IsNotNull(after);
        }

        [TestMethod]
        public async Task Ship_WaitsForAStartThatIsRegistering()
        {
            // Arrange
            var gate = new ShipFolderGate();
            var start = gate.TryEnterStart(Folder);

            // Act
            var ship = gate.EnterAsync(Folder, CancellationToken.None);
            await Task.Delay(100);
            var enteredWhileStartHeld = ship.IsCompleted;
            start.Dispose();
            using var held = await ship.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            Assert.IsFalse(enteredWhileStartHeld);
            Assert.IsNull(gate.TryEnterStart(Folder));
        }
    }
}
