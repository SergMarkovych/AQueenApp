using System.Globalization;
using AQueen.Types.Contracts;

namespace AQueen.App.Engine.Runtime;

// AB#881: counts the actions of one run that may have changed its working tree (every action
// but read_file and list_files: run_tests runs test code, which can write the tree). A
// per-command result (a criterion run, an assertion canary) describes one generation. One per
// run, rebuilt the same on resume as replayed actions advance it too; not thread-safe.
internal sealed class TreeGeneration
{
    public int Value { get; private set; }

    public void Advance() => Value++;

    // The memo key of command now: the whitespace-normalized command and the generation.
    public TreeKey KeyOf(string command) => new(TestBaseline.NormalizeCommand(command), Value);

    // The journal kind of command's result now, for an activity whose journal step was taken at
    // generation madeAt: "<kind><command>" at madeAt, "<kind><command> @tree<generation>" after
    // it, so a result graded on a later tree runs live, a resume replays it and no (step, kind)
    // repeats. Deterministic: a resume advances the generation at the same actions.
    public string JournalKindOf(string kind, string command, int madeAt)
        => kind + TestBaseline.NormalizeCommand(command)
            + (Value == madeAt ? string.Empty : " @tree" + Value.ToString(CultureInfo.InvariantCulture));
}

internal readonly record struct TreeKey(string Command, int Generation);

// AB#881: a per-command cache of one tree generation's results. A value cached for a command
// in an earlier generation is not returned once the generation advanced.
internal sealed class TreeMemo<T>(TreeGeneration generation)
{
    private readonly Dictionary<TreeKey, T> _values = [];

    public T this[string command]
    {
        get => _values.GetValueOrDefault(generation.KeyOf(command));
        set => _values[generation.KeyOf(command)] = value;
    }

    public async Task<T> GetOrRunAsync(string command, Func<CancellationToken, Task<T>> run, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(run);
        var key = generation.KeyOf(command);
        if (!_values.TryGetValue(key, out var value))
        {
            value = await run(ct).ConfigureAwait(false);
            _values[key] = value;
        }

        return value;
    }
}
