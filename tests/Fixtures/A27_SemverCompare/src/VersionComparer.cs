namespace A27_SemverCompare;

public static class VersionComparer
{
    public static int Compare(SemVersion left, SemVersion right)
    {
        var byMajor = left.Major.CompareTo(right.Major);
        if (byMajor != 0)
        {
            return byMajor;
        }

        var byMinor = left.Minor.CompareTo(right.Minor);
        if (byMinor != 0)
        {
            return byMinor;
        }

        var byPatch = left.Patch.CompareTo(right.Patch);
        if (byPatch != 0)
        {
            return byPatch;
        }

        return 0;
    }
}
