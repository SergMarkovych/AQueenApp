namespace A07_IntervalMerge;

public static class IntervalMerger
{
    public static IReadOnlyList<Interval> Merge(IEnumerable<Interval> intervals)
    {
        var ordered = intervals.OrderBy(i => i.Start).ToList();

        var merged = new List<Interval>();
        foreach (var current in ordered)
        {
            if (merged.Count > 0 && (merged[^1].OverlapsOrAdjacent(current) || merged[^1].End == current.Start))
            {
                merged[^1] = merged[^1].Union(current);
            }
            else
            {
                merged.Add(current);
            }
        }

        return merged;
    }
}
