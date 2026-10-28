using AQueen.Messages;

namespace AQueen.Helper
{
    // Typed client for the AQueenApp system API (AB#822).
    public interface ISystemHelper
    {
        // The configured model provider, default model, host and location, plus the
        // fallback provider and the escalation delegate.
        Task<SystemModelMessage> GetSystemModelAsync(CancellationToken ct = default);

        // AB#857: GET /api/system/limits — the limits a run started now gets.
        Task<RunLimitsMessage> GetLimitsAsync(CancellationToken ct = default);
    }
}
