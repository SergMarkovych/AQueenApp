using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AQueen.App.Middleware
{
    // AB#805/#806: the web UI is same-origin, so a page on another site must not be able
    // to drive the run API from the owner's browser (cross-site form/fetch POSTs,
    // DNS-rebinding pages); kept alongside AB#862's bearer token as a second check.
    // Browsers stamp every request with Sec-Fetch-Site; a state-changing /api request
    // whose value is anything but
    // same-origin (the UI) or none (typed / bookmarked) is refused with 403. Requests
    // without the header — curl, server-to-server, Comms — are not browser-originated
    // and pass unchanged.
    public static class CrossSiteApiRequestGuard
    {
        private const string SecFetchSite = "Sec-Fetch-Site";

        public static IApplicationBuilder UseCrossSiteApiRequestGuard(this IApplicationBuilder app)
        {
            ArgumentNullException.ThrowIfNull(app);

            return app.Use(async (context, next) =>
            {
                if (IsRejected(context.Request))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }

                await next(context).ConfigureAwait(false);
            });
        }

        internal static bool IsRejected(HttpRequest request)
        {
            if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsOptions(request.Method))
            {
                return false;
            }

            if (!request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!request.Headers.TryGetValue(SecFetchSite, out var values))
            {
                return false;
            }

            var site = values.ToString();
            return !string.Equals(site, "same-origin", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(site, "none", StringComparison.OrdinalIgnoreCase);
        }
    }
}
