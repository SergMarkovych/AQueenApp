using AQueen.Types.Configurations;
using Comms.Helper;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.Deliberation;

// ADR-0023: fails GovernanceLanes options with the message GovernanceLaneOptions.Validate builds,
// judged against the host environment and the --bench-non-isolated host switch, so the switch
// stops any host that is not Development at boot. A container without a host environment (a bare
// test ServiceCollection) has no environment name, which the switch treats as not Development;
// without a registered switch, the switch is absent. With the switch, the host is a bench host
// and BenchHostCommsGuard also refuses live Comms or an enabled inbox consumer; settings it cannot
// read count as unverifiable and refuse (fail closed).
public sealed class GovernanceLaneOptionsValidator(
    IHostEnvironment environment = null,
    BenchNonIsolatedSwitch benchSwitch = null,
    IOptions<CommsClientOptions> comms = null,
    IOptions<InboxConsumerOptions> inbox = null,
    IConfiguration configuration = null) : IValidateOptions<GovernanceLaneOptions>
{
    public ValidateOptionsResult Validate(string name, GovernanceLaneOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var benchHost = benchSwitch?.Present == true;
        var error = GovernanceLaneOptions.Validate(options, environment?.EnvironmentName, benchHost);
        if (error is null && benchHost)
        {
            error = BenchHostCommsGuard.Validate(
                comms?.Value?.BaseAddress,
                inbox?.Value?.Enabled ?? true,
                configuration?[BenchHostCommsGuard.LiveCommsUrlKey]);
        }
        return error is null ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(error);
    }
}
