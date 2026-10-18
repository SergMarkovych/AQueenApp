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

    // Writing a batch must be atomic: either all files land, or the filesystem
    // is left exactly as it was. The current implementation writes each file in
    // turn with NO cleanup — when a later write fails (quota), the files written
    // before it remain on disk.
    public void WriteAll(IReadOnlyList<FileEntry> entries)
    {
        var tempFiles = new List<string>();
        try
        {
            foreach (var entry in entries)
            {
                _fs.Write(entry.Path, entry.Contents);
                tempFiles.Add(entry.Path);
            }
        }
        catch
        {
            foreach (var tempFile in tempFiles)
            {
                _fs.Delete(tempFile);
            }
            throw;
        }
    }
}
