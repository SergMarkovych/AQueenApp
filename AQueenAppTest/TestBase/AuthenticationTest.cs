using System.Security.Claims;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests;

[TestClass]
public class AuthenticationTest : TestAuthenticationBase
{
    [TestMethod]
    public void DefaultInitialize_AuthenticatesAsDefaultUser_PrincipalIsSet()
    {
        var user = _httpContextAccessor.HttpContext?.User;
        Assert.IsNotNull(user, "Default test authentication should populate HttpContext.User.");
        Assert.IsTrue(user.Identity?.IsAuthenticated == true, "Default principal should be authenticated.");
        Assert.IsTrue(user.IsInRole("admin"), "Default test user should have the 'admin' role.");
    }
}
