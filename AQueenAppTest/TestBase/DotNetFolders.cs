namespace AQueen.Tests.TestBase
{
    // AB#829: a run starts only in a .NET folder with a test project, so a test that starts runs
    // in a temp folder seeds the smallest one: a test project under tests/. Returns dir.
    internal static class DotNetFolders
    {
        public static string Seed(string dir)
        {
            var project = Path.Combine(dir, "tests", "App.Tests", "App.Tests.csproj");
            Directory.CreateDirectory(Path.GetDirectoryName(project));
            File.WriteAllText(project, "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            return dir;
        }
    }
}
