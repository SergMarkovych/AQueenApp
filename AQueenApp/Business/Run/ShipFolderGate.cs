using System.Collections.Concurrent;

namespace AQueen.App.Business.Run
{
    // ADR-0025 Ship: one Keep or Discard at a time per folder. Keep switches the folder's
    // branch and commits, so two ship requests for one folder (a double click, or two tasks
    // of one project) must not interleave their git commands.
    public interface IShipFolderGate
    {
        Task<IDisposable> EnterAsync(string folder, CancellationToken ct);

        // Without waiting: the hold, or null while a Keep or Discard holds the folder. Run
        // start takes it around registration, so no task starts in a folder being shipped.
        IDisposable TryEnter(string folder);
    }

    // Singleton: the gates must outlive the scoped ShipFacade. One semaphore per folder ever
    // shipped, never removed; that is bounded by the owner's folders.
    public sealed class ShipFolderGate : IShipFolderGate
    {
        private static readonly StringComparer FolderComparer =
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(FolderComparer);

        public async Task<IDisposable> EnterAsync(string folder, CancellationToken ct)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(folder);
            var gate = _gates.GetOrAdd(Key(folder), _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct).ConfigureAwait(false);
            return new Release(gate);
        }

        public IDisposable TryEnter(string folder)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(folder);
            var gate = _gates.GetOrAdd(Key(folder), _ => new SemaphoreSlim(1, 1));
            return gate.Wait(0) ? new Release(gate) : null;
        }

        internal static string Key(string folder)
            => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));

        internal static bool SameFolder(string a, string b)
            => !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b) && FolderComparer.Equals(Key(a), Key(b));

        private sealed class Release(SemaphoreSlim gate) : IDisposable
        {
            private int _released;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _released, 1) == 0)
                {
                    gate.Release();
                }
            }
        }
    }
}
