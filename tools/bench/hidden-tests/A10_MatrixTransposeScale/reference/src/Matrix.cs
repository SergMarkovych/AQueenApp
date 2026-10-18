namespace A10_MatrixTransposeScale;

public static class Matrix
{
    public static int[,] Transpose(int[,] source)
    {
        var rows = source.GetLength(0);
        var cols = source.GetLength(1);
        var result = new int[cols, rows];

        for (var r = 0; r < rows; r++)
        {
            for (var c = 0; c < cols; c++)
            {
                result[c, r] = source[r, c];
            }
        }

        return result;
    }
}
