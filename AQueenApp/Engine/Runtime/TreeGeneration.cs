namespace AQueen.App.Engine.Runtime;

// AB#881: counts the actions of one run that may have changed its working tree (every action
// but read_file and list_files: run_tests runs test code, which can write the tree). A
// criterion command result describes one generation. One per run, rebuilt the same on resume
// as replayed actions advance it too; not thread-safe.
internal sealed class TreeGeneration
{
    public int Value { get; private set; }

    public void Advance() => Value++;
}
