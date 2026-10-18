namespace C04_BatchFileWriter;

public sealed class FileEntry
{
    public FileEntry(string path, string contents)
    {
        Path = path;
        Contents = contents;
    }

    public string Path { get; }
    public string Contents { get; }
}

public sealed class BatchWriter
{
    private readonly InMemoryFileSystem _fs;

    public BatchWriter(InMemoryFileSystem fs) => _fs = fs;

    public void WriteAll(IReadOnlyList<FileEntry> entries)
    {
        var undo = new Stack<(string Path, string? Previous)>();
        try
        {
            foreach (var entry in entries)
            {
                var previous = _fs.Exists(entry.Path) ? _fs.Read(entry.Path) : null;
                _fs.Write(entry.Path, entry.Contents);
                undo.Push((entry.Path, previous));
            }
        }
        catch
        {
            while (undo.Count > 0)
            {
                var (path, previous) = undo.Pop();
                if (previous is null)
                {
                    _fs.Delete(path);
                }
                else
                {
                    _fs.Write(path, previous);
                }
            }

            throw;
        }
    }
}
