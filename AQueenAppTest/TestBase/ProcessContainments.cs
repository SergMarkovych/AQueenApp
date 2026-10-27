using AQueen.App.Engine.Runtime;
using Microsoft.Win32.SafeHandles;

namespace AQueen.Tests.TestBase
{
    // AB#845: test doubles for the launcher's containment seam. Recording observes what the
    // launcher hands the seam; Uncontained assigns nothing, so a test can show what an
    // uncontained command leaves behind; Refusing fails the assignment.
    internal sealed class RecordingContainment(bool contain = false, bool refuse = false) : IProcessContainment
    {
        private readonly IProcessContainment _real = contain ? ProcessContainment.ForCurrentPlatform() : null;

        public List<RecordingContainer> Containers { get; } = [];

        public static RecordingContainment Uncontained() => new();

        public static RecordingContainment Refusing() => new(refuse: true);

        public IProcessContainer Create()
        {
            var container = new RecordingContainer(_real?.Create(), refuse);
            Containers.Add(container);
            return container;
        }
    }

    internal sealed class RecordingContainer(IProcessContainer inner, bool refuse) : IProcessContainer
    {
        public List<int> Added { get; } = [];

        public int Terminations { get; private set; }

        public bool Disposed { get; private set; }

        public bool IsRevoked => inner?.IsRevoked ?? false;

        public void Add(SafeProcessHandle process, int processId)
        {
            if (refuse)
            {
                throw new InvalidOperationException("containment refused by the test double");
            }

            Added.Add(processId);
            inner?.Add(process, processId);
        }

        public void Terminate()
        {
            Terminations++;
            inner?.Terminate();
        }

        public void Dispose()
        {
            Disposed = true;
            inner?.Dispose();
        }
    }
}
