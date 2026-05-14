using AQueen.Types.Gateway;

namespace AQueen.App.Engine.ModelGateway;

// Append-only audit sink for ModelGateway calls. Each Gateway invocation
// produces one row per attempt (success, retry, or terminal failure).
// See docs/03-runtime-security.md §8.
public interface IModelCallAuditor
{
    Task WriteAsync(ModelCallAuditRow row, CancellationToken ct);
}
