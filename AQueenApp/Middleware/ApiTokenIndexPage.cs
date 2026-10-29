using System.Net;
using System.Text.Encodings.Web;
using AQueen.App.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AQueen.App.Middleware
{
    // AB#862: the dashboard gets the API token from the page it is served. GET / and
    // GET /index.html return wwwroot/index.html with the token written into its
    // <meta name="aqueen-api-token"> tag, only when the request's Host (and Origin, when sent)
    // is a loopback name and the connection is from a loopback address; otherwise the tag
    // stays empty and the API answers 401. The page is no-store, so the token is not cached.
    // The CSP (SecurityHeaders) has no inline script, so only same-origin app.js reads the tag.
    //
    // Limit: any process on this machine can GET the page from localhost and read the token,
    // so this keeps out callers that do not have it (stray scripts, a run's leftover code
    // posting to the API), not code that sets out to fetch it. The boundary against agent-run
    // code is a separate run identity (AB#845 Phase 3).
    public static class ApiTokenIndexPage
    {
        internal const string TokenTag = "<meta name=\"aqueen-api-token\" content=\"\">";

        private const string IndexFile = "index.html";

        public static IApplicationBuilder UseApiTokenIndexPage(this IApplicationBuilder app)
        {
            ArgumentNullException.ThrowIfNull(app);

            var environment = app.ApplicationServices.GetRequiredService<IWebHostEnvironment>();
            var apiToken = app.ApplicationServices.GetRequiredService<IApiToken>();
            return app.Use(async (context, next) =>
            {
                var request = context.Request;
                var file = IsIndexRequest(request) ? environment.WebRootFileProvider.GetFileInfo(IndexFile) : null;
                if (file is null || !file.Exists)
                {
                    await next(context).ConfigureAwait(false);
                    return;
                }

                var ct = context.RequestAborted;
                string html;
                var stream = file.CreateReadStream();
                await using (stream.ConfigureAwait(false))
                {
                    using var reader = new StreamReader(stream);
                    html = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
                }

                if (IsLoopback(context))
                {
                    var token = await apiToken.GetAsync(ct).ConfigureAwait(false);
                    html = html.Replace(
                        TokenTag, $"<meta name=\"aqueen-api-token\" content=\"{HtmlEncoder.Default.Encode(token)}\">", StringComparison.Ordinal);
                }

                var response = context.Response;
                response.ContentType = "text/html; charset=utf-8";
                response.Headers.CacheControl = "no-store";
                if (HttpMethods.IsHead(request.Method))
                {
                    return;
                }

                await response.WriteAsync(html, ct).ConfigureAwait(false);
            });
        }

        private static bool IsIndexRequest(HttpRequest request)
            => (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method))
                && (request.Path == "/" || string.Equals(request.Path.Value, "/" + IndexFile, StringComparison.OrdinalIgnoreCase));

        // The in-process test server has no remote address; Kestrel always sets one.
        internal static bool IsLoopback(HttpContext context)
        {
            var remote = context.Connection.RemoteIpAddress;
            if (remote is not null && !IPAddress.IsLoopback(remote))
            {
                return false;
            }

            if (!IsLoopbackHost(context.Request.Host.Host))
            {
                return false;
            }

            var origin = context.Request.Headers.Origin;
            if (origin.Count == 0)
            {
                return true;
            }

            return origin.Count == 1
                && Uri.TryCreate(origin[0], UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                && IsLoopbackHost(uri.Host);
        }

        private static bool IsLoopbackHost(string host)
        {
            if (string.IsNullOrEmpty(host))
            {
                return false;
            }

            if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return IPAddress.TryParse(host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address);
        }
    }
}
