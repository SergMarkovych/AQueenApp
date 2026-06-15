namespace A30_IbanValidate;

public static class IbanValidator
{
    public static bool IsValid(string iban)
    {
        var normalized = iban.Replace(" ", string.Empty).ToUpperInvariant();
        if (normalized.Length < 4)
        {
            return false;
        }

        var rearranged = IbanRearranger.MoveCheckPrefixToEnd(normalized);

        var remainder = 0;
        foreach (var ch in rearranged)
        {
            if (char.IsDigit(ch))
            {
                remainder = (remainder * 10 + (ch - '0')) % 97;
            }
            else
            {
                var value = ch - 'A' + 10;
                remainder = (remainder * 100 + value) % 97;
            }
        }

        return remainder == 0;
    }
}
