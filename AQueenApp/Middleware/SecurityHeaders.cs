using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AQueen.App.Middleware
{
    // AB#814: the dashboard carries the API token (AB#862), so another page must not be able to
    // frame it (clickjacking a Stop / Send answer click) or load foreign script into
    // it. Every response — static UI files included — carries a strict same-origin
    // CSP and the matching legacy headers. Registered before the index page and
    // UseStaticFiles because both short-circuit the pipeline.
    public static class SecurityHeaders
    {
        internal const string ContentSecurityPolicy =
            "default-src 'self'; img-src 'self' data:; object-src 'none'; base-uri 'none'; "
            + "form-action 'self'; frame-ancestors 'none'";

        public static IApplicationBuilder UseSecurityHeaders(this IApplicationBuilder app)
        {
            ArgumentNullException.ThrowIfNull(app);

            return app.Use(async (context, next) =>
            {
                var headers = context.Response.Headers;
                headers["Content-Security-Policy"] = ContentSecurityPolicy;
                headers["X-Frame-Options"] = "DENY";
                headers["X-Content-Type-Options"] = "nosniff";
                headers["Referrer-Policy"] = "no-referrer";

                await next(context).ConfigureAwait(false);
            });
        }
    }
}
