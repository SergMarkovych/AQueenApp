using AQueen.Types.Configurations;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.Deliberation;

// ADR-0023: fails GovernanceLanes options with the message GovernanceLaneOptions.Validate builds,
// judged against the host environment, so the bench-only non-isolated override stops any host
// that is not Development at boot. A container without a host environment (a bare test
// ServiceCollection) has no environment name, which the override treats as not Development.
public sealed class GovernanceLaneOptionsValidator(IHostEnvironment environment = null) : IValidateOptions<GovernanceLaneOptions>
{
    public ValidateOptionsResult Validate(string name, GovernanceLaneOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var error = GovernanceLaneOptions.Validate(options, environment?.EnvironmentName);
        return error is null ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(error);
    }
}
