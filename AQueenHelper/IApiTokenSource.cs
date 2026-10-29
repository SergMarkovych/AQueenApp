namespace AQueen.Helper
{
    /// <summary>
    /// AB#862: where a client gets the AQueenApp API token it sends as
    /// <c>Authorization: Bearer &lt;token&gt;</c>. Returns null when there is none.
    /// </summary>
    public interface IApiTokenSource
    {
        Task<string> GetTokenAsync(CancellationToken ct);
    }
}
