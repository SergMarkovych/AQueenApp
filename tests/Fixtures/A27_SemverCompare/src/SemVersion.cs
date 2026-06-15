namespace A27_SemverCompare;

public readonly record struct SemVersion(int Major, int Minor, int Patch, string Prerelease)
{
    public static SemVersion Parse(string text)
    {
        var core = text;
        var prerelease = string.Empty;

        var parts = core.Split('.');
        return new SemVersion(
            int.Parse(parts[0]),
            int.Parse(parts[1]),
            int.Parse(parts[2]),
            prerelease);
    }
}
