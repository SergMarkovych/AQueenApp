namespace AQueen.Tests
{
    /// <summary>
    /// Test-time path resolution. AppContext.BaseDirectory points at the AppTest project's bin output,
    /// so walk up to the solution root to find sibling project folders.
    /// </summary>
    public static class LocalConfig
    {
        private static readonly string SolutionRoot = ResolveSolutionRoot();

        public static string WebHostingEnvironmentRoot => Path.Combine(SolutionRoot, "AQueenApp", "wwwroot");

        public static string TestRootPath => Path.Combine(SolutionRoot, "AQueenAppTest");

        public static string AppSettingsPath => Path.Combine(SolutionRoot, "AQueenApp", "appsettings.json");

        public static string AppSettingsDevelopmentPath => Path.Combine(SolutionRoot, "AQueenApp", "appsettings.Development.json");

        public static string AppSettingsUnitTestPath => Path.Combine(TestRootPath, "appsettings.UnitTest.json");

        public static string TestDataPath => Path.Combine(TestRootPath, "Data");

        private static string ResolveSolutionRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && dir.GetFiles("*.slnx").Length == 0 && dir.GetFiles("*.sln").Length == 0)
            {
                dir = dir.Parent;
            }
            return dir?.FullName ?? AppContext.BaseDirectory;
        }
    }
}
