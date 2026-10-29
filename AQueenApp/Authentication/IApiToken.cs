namespace AQueen.App.Authentication;

// AB#862: the run API's bearer token (ApiTokenContract). Read from the host-only secret store,
// or created there on the host's first start; stable across restarts.
public interface IApiToken
{
    Task<string> GetAsync(CancellationToken ct);
}
