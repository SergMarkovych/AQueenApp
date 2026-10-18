namespace A07_IntervalMerge;

public readonly record struct Interval(int Start, int End)
{
    public bool OverlapsOrAdjacent(Interval other)
    {
        return Start < other.End && other.Start < End;
    }

    public Interval Union(Interval other)
    {
        return new Interval(Math.Min(Start, other.Start), Math.Max(End, other.End));
    }

    public Interval WithEnd(int end)
    {
        return new Interval(Start, end);
    }
}
