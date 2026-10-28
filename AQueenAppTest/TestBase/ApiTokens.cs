using System.Net.Http.Headers;
using AQueen.App.Engine.ModelGateway;
using AQueen.Tests.Mocks;
using AQueen.Types;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AQueen.Tests.TestBase
{
    // AB#862: every WebApplicationFactory host runs on an in-memory host secret store, so no
    // test reads or writes the owner's real %LOCALAPPDATA%\AQueen\secrets, and its API token
    // is a known value the test clients send.
    internal static class ApiTokens
    {
        public const string TestToken = "aqueen-test-api-token-0123456789abcdefghijkl";

        public static IWebHostBuilder UseTestApiToken(this IWebHostBuilder builder, IHostSecretStore store = null)
        {
            var secrets = store ?? new InMemoryHostSecretStore().With(ApiTokenContract.SecretName, TestToken);
            return builder.ConfigureTestServices(services => services.Replace(ServiceDescriptor.Singleton(secrets)));
        }

        public static HttpClient WithApiToken(this HttpClient client, string token = TestToken)
        {
            ArgumentNullException.ThrowIfNull(client);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(ApiTokenContract.Scheme, token);
            return client;
        }
    }
}
