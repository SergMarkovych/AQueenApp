namespace AQueen.App.Business.SystemModel
{
    // AB#839: when this host process started, so the dashboard can tell a restart from a
    // dropped connection. Singleton; read from the clock once, when the host builds it at
    // startup (Startup.Configure).
    public interface IHostStartTime
    {
        DateTimeOffset StartedAt { get; }
    }

    public sealed class HostStartTime(TimeProvider clock) : IHostStartTime
    {
        public DateTimeOffset StartedAt { get; } = (clock ?? throw new ArgumentNullException(nameof(clock))).GetUtcNow();
    }
}
