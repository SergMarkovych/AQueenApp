using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests;

/// <summary>
/// Base class for tests that need an authenticated principal in HttpContext.
/// Replace the principal-builder with your real auth model.
/// </summary>
public abstract class TestAuthenticationBase : TestServiceBase
{
    protected readonly IHttpContextAccessor _httpContextAccessor;

    protected TestAuthenticationBase() : base()
    {
        _httpContextAccessor = _serviceHelper.GetRequiredService<IHttpContextAccessor>();
    }

    [TestInitialize]
    public void AuthenticateAsDefaultUser()
    {
        AuthenticateAs("test-admin", "admin");
    }

    public void AuthenticateAs(string userId, params string[] roles)
    {
        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, userId),
                new Claim(ClaimTypes.Name, userId),
                ..roles.Select(r => new Claim(ClaimTypes.Role, r)),
            ],
            authenticationType: "TestAuth");

        _httpContextAccessor.HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(identity),
        };
    }
}
