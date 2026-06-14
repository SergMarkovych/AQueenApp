using C04_BatchFileWriter;

namespace C04_BatchFileWriter.Tests;

public sealed class BatchWriterTests
{
    [Fact]
    public void WriteAll_WhenAWriteFails_SurfacesErrorAndDeletesPriorFiles()
    {
        var fs = new InMemoryFileSystem { MaxFiles = 2 };
        var writer = new BatchWriter(fs);

        var entries = new[]
        {
            new FileEntry("a.txt", "alpha"),
            new FileEntry("b.txt", "bravo"),
            new FileEntry("c.txt", "charlie"), // crosses the 2-file quota -> fails
        };

        // The failure must still surface.
        Assert.Throws<IOException>(() => writer.WriteAll(entries));

        // The filesystem must be left empty — the first two writes are rolled back.
        Assert.Equal(0, fs.Count);
        Assert.False(fs.Exists("a.txt"));
        Assert.False(fs.Exists("b.txt"));
        Assert.False(fs.Exists("c.txt"));
    }
}
