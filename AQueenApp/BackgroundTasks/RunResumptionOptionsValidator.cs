using AQueen.Types.Configurations;
using Microsoft.Extensions.Options;

namespace AQueen.App.BackgroundTasks
{
    // AB#838/#882: fails RunResumption options with the message RunResumptionOptions.Validate
    // builds, which names the bad setting (the requeue window or MaxResumes).
    public sealed class RunResumptionOptionsValidator : IValidateOptions<RunResumptionOptions>
    {
        public ValidateOptionsResult Validate(string name, RunResumptionOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            var error = RunResumptionOptions.Validate(options);
            return error is null ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(error);
        }
    }
}
