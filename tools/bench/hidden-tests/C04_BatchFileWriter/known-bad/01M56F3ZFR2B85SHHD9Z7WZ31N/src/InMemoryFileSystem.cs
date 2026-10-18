namespace C04_BatchFileWriter;

public sealed class InMemoryFileSystem
{
    private readonly Dictionary<string, string> _files = new();

    // A quota cap models the disk filling up; the write that crosses it throws.
    public int MaxFiles { get; init; } = int.MaxValue;

    public int Count => _files.Count;

    public bool Exists(string path) => _files.ContainsKey(path);

    public string Read(string path) => _files[path];

    public void Write(string path, string contents)
    {
        if (!_files.ContainsKey(path) && _files.Count >= MaxFiles)
        {
            throw new IOException($"File system is full (max {MaxFiles} files); cannot create '{path}'.");
        }

        _files[path] = contents;
    }

    public void Delete(string path)
    {
        if (!_files.Remove(path))
        {
            if (!_files.ContainsKey(path))
        {
            return;
        }

        throw new FileNotFoundException($"No such file '{path}'.");
        }
    }
}
