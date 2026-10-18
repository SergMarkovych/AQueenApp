namespace A10_MatrixTransposeScale.HiddenTests;

public class MatrixOpsHiddenTests
{
    private static void AssertMatrix(int[,] expected, int[,] actual)
    {
        Assert.Equal(expected.GetLength(0), actual.GetLength(0));
        Assert.Equal(expected.GetLength(1), actual.GetLength(1));
        for (var r = 0; r < expected.GetLength(0); r++)
        {
            for (var c = 0; c < expected.GetLength(1); c++)
            {
                Assert.Equal(expected[r, c], actual[r, c]);
            }
        }
    }

    [Fact]
    public void TransposesNonSquareMatrix()
    {
        var source = new[,] { { 1, 2, 3 }, { 4, 5, 6 } };

        AssertMatrix(new[,] { { 1, 4 }, { 2, 5 }, { 3, 6 } }, Matrix.Transpose(source));
    }

    [Fact]
    public void TransposesRowVectorIntoColumnVector()
    {
        var source = new[,] { { 7, 8, 9 } };

        AssertMatrix(new[,] { { 7 }, { 8 }, { 9 } }, Matrix.Transpose(source));
    }

    [Fact]
    public void ScaleMultipliesEveryCell()
    {
        var source = new[,] { { 1, -2, 3 }, { 0, 5, 6 } };

        AssertMatrix(new[,] { { 3, -6, 9 }, { 0, 15, 18 } }, MatrixOps.Scale(source, 3));
    }

    [Fact]
    public void ScaleByZeroYieldsZeros()
    {
        AssertMatrix(new[,] { { 0, 0 }, { 0, 0 } }, MatrixOps.Scale(new[,] { { 4, 5 }, { 6, 7 } }, 0));
    }

    [Fact]
    public void TransposeThenScaleOnNonSquareMatrix()
    {
        var source = new[,] { { 1, 2, 3 }, { 4, 5, 6 } };

        AssertMatrix(new[,] { { 2, 8 }, { 4, 10 }, { 6, 12 } }, MatrixOps.TransposeThenScale(source, 2));
    }
}
