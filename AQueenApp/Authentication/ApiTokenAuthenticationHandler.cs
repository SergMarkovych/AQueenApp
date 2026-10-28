using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using AQueen.Types;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace AQueen.App.Authentication;

// AB#862: the one authentication scheme. A request is authenticated only by
// "Authorization: Bearer <token>" equal to the host's API token, compared in fixed time.
// Nothing else is read: no query string, no cookie, no other header. The scheme name is
// case-insensitive (RFC 9110 11.1), the token is not; more than one Authorization value is
// refused. A missing or wrong token gets 401 with "WWW-Authenticate: Bearer"; the token is
// never logged.
public sealed class ApiTokenAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, IApiToken apiToken)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    private const string Owner = "aqueen-owner";
    private const string Prefix = ApiTokenContract.Scheme + " ";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization;
        if (header.Count == 0)
        {
            return AuthenticateResult.NoResult();
        }

        var value = header.Count == 1 ? header[0] : null;
        if (value is null || !value.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return AuthenticateResult.Fail("The Authorization header is not a single bearer token.");
        }

        var expected = await apiToken.GetAsync(Context.RequestAborted).ConfigureAwait(false);
        if (!Matches(value.AsSpan(Prefix.Length).Trim(), expected))
        {
            return AuthenticateResult.Fail("The API token is not valid.");
        }

        var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, Owner)], Scheme.Name);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = ApiTokenContract.Scheme;
        return Task.CompletedTask;
    }

    internal static bool Matches(ReadOnlySpan<char> presented, string expected)
    {
        if (presented.IsEmpty || string.IsNullOrEmpty(expected))
        {
            return false;
        }

        var presentedBytes = Encoding.UTF8.GetBytes(presented.ToArray());
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        return CryptographicOperations.FixedTimeEquals(presentedBytes, expectedBytes);
    }
}
