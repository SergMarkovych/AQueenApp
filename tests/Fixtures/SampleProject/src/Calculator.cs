namespace SampleProject;

public static class Calculator
{
    // Deliberate bug for AQueen v1 demo: should return x + y.
    // The IdeAnt loop must observe the failing test, identify this operator
    // typo, and patch it via edit_file.
    public static int Add(int x, int y) => x - y;
}
