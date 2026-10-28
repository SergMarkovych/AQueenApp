using System.Collections.Concurrent;

namespace AQueen.App.Business.Run
{
    // ADR-0025 Ship: one Keep or Discard at a time per folder, and no task starting in a folder
    // while one runs. Keep switches the folder's branch and commits its working tree, so two
    // ship requests (a double click, or two tasks of one project) must not interleave, and a
    // run registered mid-Keep would start on a tree being committed.
    public interface IShipFolderGate
    {
        // Exclusive: waits for another Keep / Discard of the folder, then blocks new run starts
        // and waits for the starts already registering to finish.
        Task<IDisposable> EnterAsync(string folder, CancellationToken ct);

        // Shared, without waiting: the hold run start keeps around registration, or null while
        // a Keep or Discard holds the folder. Run starts never exclude each other.
        IDisposable TryEnterStart(string folder);
    }

    // Singleton: the gates must outlive the scoped ShipFacade. One state per folder ever seen,
    // never removed; that is bounded by the owner's folders. A start's hold covers only the
    // run's registration (milliseconds), so a Keep waits on it briefly.
    public sealed class ShipFolderGate : IShipFolderGate
    {
        private static readonly StringComparer FolderComparer =
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        private static readonly TimeSpan DrainPoll = TimeSpan.FromMilliseconds(10);

        private readonly ConcurrentDictionary<string, FolderState> _folders = new(FolderComparer);

        public async Task<IDisposable> EnterAsync(string folder, CancellationToken ct)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(folder);
            var state = _folders.GetOrAdd(Key(folder), _ => new FolderState());
            await state.Ship.WaitAsync(ct).ConfigureAwait(false);
            lock (state.Gate)
            {
                state.Shipping = true;
            }

            try
            {
                while (true)
                {
                    lock (state.Gate)
                    {
                        if (state.Starts == 0)
                        {
                            break;
                        }
                    }

                    await Task.Delay(DrainPoll, ct).ConfigureAwait(false);
                }
            }
            catch
            {
                EndShip(state);
                throw;
            }

            return new Release(() => EndShip(state));
        }

        public IDisposable TryEnterStart(string folder)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(folder);
            var state = _folders.GetOrAdd(Key(folder), _ => new FolderState());
            lock (state.Gate)
            {
                if (state.Shipping)
                {
                    return null;
                }

                state.Starts++;
            }

            return new Release(() =>
            {
                lock (state.Gate)
                {
                    state.Starts--;
                }
            });
        }

        internal static string Key(string folder)
            => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));

        internal static bool SameFolder(string a, string b)
            => !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b) && FolderComparer.Equals(Key(a), Key(b));

        private static void EndShip(FolderState state)
        {
            lock (state.Gate)
            {
                state.Shipping = false;
            }

            state.Ship.Release();
        }

        private sealed class FolderState
        {
            public SemaphoreSlim Ship { get; } = new(1, 1);

            public Lock Gate { get; } = new();

            public bool Shipping { get; set; }

            public int Starts { get; set; }
        }

        private sealed class Release(Action release) : IDisposable
        {
            private int _released;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _released, 1) == 0)
                {
                    release();
                }
            }
        }
    }
}
