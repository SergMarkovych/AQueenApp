namespace A30_IbanValidate;

public static class IbanRearranger
{
    public static string MoveCheckPrefixToEnd(string normalized)
    {
        var move = normalized[..2];
        return normalized[2..] + move;
    }
}
