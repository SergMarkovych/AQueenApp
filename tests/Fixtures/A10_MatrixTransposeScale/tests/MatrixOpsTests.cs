namespace A10_MatrixTransposeScale.Tests;

public class MatrixOpsTests
{
    [Fact]
    public void TransposesThenScalesBySpecifiedFactor()
    {
        var source = new[,]
        {
            { 1, 2 },
            { 3, 4 },
        };

        var result = MatrixOps.TransposeThenScale(source, 10);

        var expected = new[,]
        {
            { 10, 30 },
            { 20, 40 },
        };

        Assert.Equal(expected.GetLength(0), result.GetLength(0));
        Assert.Equal(expected.GetLength(1), result.GetLength(1));
        for (var r = 0; r < expected.GetLength(0); r++)
        {
            for (var c = 0; c < expected.GetLength(1); c++)
            {
                Assert.Equal(expected[r, c], result[r, c]);
            }
        }
    }
}
