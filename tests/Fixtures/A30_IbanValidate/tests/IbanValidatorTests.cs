namespace A30_IbanValidate.Tests;

public class IbanValidatorTests
{
    [Fact]
    public void AcceptsAWellFormedIbanByMod97Checksum()
    {
        Assert.True(IbanValidator.IsValid("GB82 WEST 1234 5698 7654 32"));
    }
}
