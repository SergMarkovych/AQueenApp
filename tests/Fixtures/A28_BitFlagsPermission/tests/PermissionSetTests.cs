namespace A28_BitFlagsPermission.Tests;

public class PermissionSetTests
{
    [Fact]
    public void GrantingRepeatedAndDistinctFlagsKeepsThemIndependent()
    {
        var set = new PermissionSet();
        set.Grant(Permission.Read, Permission.Read, Permission.Delete);

        Assert.True(set.Has(Permission.Read));
        Assert.True(set.Has(Permission.Delete));
        Assert.False(set.Has(Permission.Write));
    }
}
