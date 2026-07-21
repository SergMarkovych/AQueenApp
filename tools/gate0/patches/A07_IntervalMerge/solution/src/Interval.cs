namespace A07_IntervalMerge;

public readonly record struct Interval(int Start, int End)
{
    public bool OverlapsOrAdjacent(Interval other)
    {
        return Start <= other.End && other.Start <= End;
    }

    public Interval Union(Interval other)
    {
        int newStart = Math.Min(Start, other.Start);
        int newEnd = Math.Max(End, other.End);
        if (newStart == other.Start && newEnd == other.End)
        {
            return other;
        }
        else
        {
            return new Interval(newStart, newEnd);
        }
    }
}
