using AQueen.Types.Configurations;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.Deliberation;

// ADR-0023: fails GovernanceLanes options with the message GovernanceLaneOptions.Validate builds,
// judged against the host environment and the --bench-non-isolated host switch, so the switch
// stops any host that is not Development at boot. A container without a host environment (a bare
// test ServiceCollection) has no environment name, which the switch treats as not Development;
// without a registered switch, the switch is absent.
public sealed class GovernanceLaneOptionsValidator(IHostEnvironment environment = null, BenchNonIsolatedSwitch benchSwitch = null) : IValidateOptions<GovernanceLaneOptions>
{
    public ValidateOptionsResult Validate(string name, GovernanceLaneOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var error = GovernanceLaneOptions.Validate(options, environment?.EnvironmentName, benchSwitch?.Present == true);
        return error is null ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(error);
    }
}
