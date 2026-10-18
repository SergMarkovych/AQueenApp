namespace C04_BatchFileWriter.HiddenTests;

public sealed class BatchWriterHiddenTests
{
    [Fact]
    public void WriteAll_WhenFailing_RestoresOverwrittenFile()
    {
        var fs = new InMemoryFileSystem { MaxFiles = 2 };
        fs.Write("a.txt", "old");
        var writer = new BatchWriter(fs);

        Assert.Throws<IOException>(() => writer.WriteAll(new[]
        {
            new FileEntry("a.txt", "new"),
            new FileEntry("b.txt", "bravo"),
            new FileEntry("c.txt", "charlie"),
        }));

        Assert.Equal(1, fs.Count);
        Assert.Equal("old", fs.Read("a.txt"));
        Assert.False(fs.Exists("b.txt"));
    }

    [Fact]
    public void WriteAll_WhenFailing_KeepsPreExistingFileThatWasNeverWritten()
    {
        var fs = new InMemoryFileSystem { MaxFiles = 2 };
        fs.Write("x.txt", "keep");
        var writer = new BatchWriter(fs);

        Assert.Throws<IOException>(() => writer.WriteAll(new[]
        {
            new FileEntry("a.txt", "alpha"),
            new FileEntry("b.txt", "bravo"),
            new FileEntry("x.txt", "replaced"),
        }));

        Assert.Equal(1, fs.Count);
        Assert.Equal("keep", fs.Read("x.txt"));
        Assert.False(fs.Exists("a.txt"));
    }

    [Fact]
    public void WriteAll_WhenAllFit_WritesEveryFile()
    {
        var fs = new InMemoryFileSystem { MaxFiles = 3 };
        var writer = new BatchWriter(fs);

        writer.WriteAll(new[]
        {
            new FileEntry("a.txt", "alpha"),
            new FileEntry("b.txt", "bravo"),
            new FileEntry("c.txt", "charlie"),
        });

        Assert.Equal(3, fs.Count);
        Assert.Equal("charlie", fs.Read("c.txt"));
    }

    [Fact]
    public void WriteAll_WhenFirstWriteFails_LeavesExistingFilesUntouched()
    {
        var fs = new InMemoryFileSystem { MaxFiles = 1 };
        fs.Write("x.txt", "keep");
        var writer = new BatchWriter(fs);

        Assert.Throws<IOException>(() => writer.WriteAll(new[]
        {
            new FileEntry("a.txt", "alpha"),
        }));

        Assert.Equal(1, fs.Count);
        Assert.Equal("keep", fs.Read("x.txt"));
    }
}
