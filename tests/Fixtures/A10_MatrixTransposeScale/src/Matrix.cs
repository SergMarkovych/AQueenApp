namespace A10_MatrixTransposeScale;

public static class Matrix
{
    public static int[,] Transpose(int[,] source)
    {
        var rows = source.GetLength(0);
        var cols = source.GetLength(1);
        var result = new int[rows, cols];

        for (var r = 0; r < rows; r++)
        {
            for (var c = 0; c < cols; c++)
            {
                result[r, c] = source[r, c];
            }
        }

        return result;
    }
}
