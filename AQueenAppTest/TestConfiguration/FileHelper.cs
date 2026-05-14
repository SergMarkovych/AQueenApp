namespace AQueen.Tests
{
    public static class FileHelper
    {
        internal static string LoadFileFromTestDataFolder(string fileName, string subPath)
        {
            string path = Path.Combine(LocalConfig.TestDataPath, subPath, $"{fileName}.json");
            return File.ReadAllText(path);
        }
    }
}
