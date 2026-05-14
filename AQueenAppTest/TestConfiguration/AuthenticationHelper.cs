using System.Security.Claims;
using Microsoft.AspNetCore.Http;

namespace AQueen.Tests
{
    /// <summary>
    /// Builds a ClaimsPrincipal for tests. Swap for your real provider's token issuance when needed.
    /// </summary>
    internal static class AuthenticationHelper
    {
        public static ClaimsPrincipal BuildPrincipal(string userId, params string[] roles)
        {
            var claims = new List<Claim>
            {
                new(ClaimTypes.NameIdentifier, userId),
                new(ClaimTypes.Name, userId),
            };
            claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));

            var identity = new ClaimsIdentity(claims, authenticationType: "TestAuth");
            return new ClaimsPrincipal(identity);
        }

        public static void Apply(IHttpContextAccessor accessor, ClaimsPrincipal principal)
        {
            accessor.HttpContext = new DefaultHttpContext { User = principal };
        }
    }
}
