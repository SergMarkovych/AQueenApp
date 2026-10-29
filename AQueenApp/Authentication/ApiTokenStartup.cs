namespace AQueen.App.Authentication;

// AB#862: creates (or reads) the API token when the host starts, so AQueenHelper finds it in
// the host-only store before the first request reaches the API. A store that cannot be read
// (a corrupted secret file) fails startup.
public sealed class ApiTokenStartup(IApiToken apiToken) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => apiToken.GetAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
