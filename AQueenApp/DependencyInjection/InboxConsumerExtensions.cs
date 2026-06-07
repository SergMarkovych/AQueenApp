using AQueen.App.BackgroundTasks;
using AQueen.Types.Configurations;
using Microsoft.Extensions.Hosting;

namespace AQueen.App.DependencyInjection;

public static partial class ServicesExtensions
{
    // Registers the Comms inbox consumer (AB#365) ADDITIVELY and BEHIND CONFIG.
    // The hosted service + starter are only registered when InboxConsumer:Enabled
    // is true, so when the section is absent the host is byte-for-byte unchanged.
    // The consumer itself also self-guards on the flag, so a registered-but-
    // disabled service is a harmless no-op.
    public static void AddInboxConsumer(this IServiceCollection services, IConfiguration configuration)
    {
        var enabled = configuration
            .GetSection(InboxConsumerOptions.SectionName)
            .GetValue<bool>(nameof(InboxConsumerOptions.Enabled));

        if (!enabled)
        {
            return;
        }

        // The run-start seam. Registered through the interface so the consumer is
        // testable with a fake and the engine stays untouched.
        services.AddScoped<IInboxRunStarter, RunFacadeInboxRunStarter>();
        services.AddHostedService<CommsInboxConsumer>();
    }
}
