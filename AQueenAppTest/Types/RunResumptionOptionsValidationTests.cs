using AQueen.App.DependencyInjection;
using AQueen.Types.Configurations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Types
{
    // AB#838: RunResumption:PendingRequeueWindow bounds how old a run still Pending at
    // boot may be and still be re-enqueued. Absent = 24h; negative, over 365 days or
    // misspelled fails.
    [TestClass]
    public class RunResumptionOptionsValidationTests
    {
        [TestMethod]
        public void AddConfigurations_NoSection_DefaultsTheWindowTo24Hours()
        {
            // Retrieve
            using var provider = Build(new Dictionary<string, string>());

            // Capture
            var options = provider.GetRequiredService<IOptions<RunResumptionOptions>>().Value;

            // Assert
            Assert.AreEqual(TimeSpan.FromHours(24), options.PendingRequeueWindow);
        }

        [TestMethod]
        public void AddConfigurations_BindsTheWindow()
        {
            // Retrieve
            using var provider = Build(new Dictionary<string, string> { ["RunResumption:PendingRequeueWindow"] = "02:30:00" });

            // Capture
            var options = provider.GetRequiredService<IOptions<RunResumptionOptions>>().Value;

            // Assert
            Assert.AreEqual(TimeSpan.FromMinutes(150), options.PendingRequeueWindow);
        }

        [TestMethod]
        public void AddConfigurations_NegativeWindow_FailsOptionsValidation()
        {
            // Retrieve
            using var provider = Build(new Dictionary<string, string> { ["RunResumption:PendingRequeueWindow"] = "-01:00:00" });

            // Capture
            var thrown = Assert.ThrowsExactly<OptionsValidationException>(
                () => provider.GetRequiredService<IOptions<RunResumptionOptions>>().Value);

            // Assert
            StringAssert.Contains(thrown.Message, "RunResumption:PendingRequeueWindow");
        }

        [TestMethod]
        public void Validate_MaxValueWindow_IsRejected()
        {
            // Retrieve
            var options = new RunResumptionOptions { PendingRequeueWindow = TimeSpan.MaxValue };

            // Capture
            var error = RunResumptionOptions.Validate(options);

            // Assert
            Assert.IsNotNull(error);
            StringAssert.Contains(error, "RunResumption:PendingRequeueWindow");
        }

        [TestMethod]
        public void Validate_TheUpperBound_IsAccepted()
        {
            // Retrieve
            var options = new RunResumptionOptions { PendingRequeueWindow = RunResumptionOptions.MaxPendingRequeueWindow };

            // Capture
            var error = RunResumptionOptions.Validate(options);

            // Assert
            Assert.IsNull(error);
        }

        [TestMethod]
        public void AddConfigurations_WindowOverAYear_FailsOptionsValidation()
        {
            // Retrieve
            using var provider = Build(new Dictionary<string, string> { ["RunResumption:PendingRequeueWindow"] = "366.00:00:00" });

            // Capture
            var thrown = Assert.ThrowsExactly<OptionsValidationException>(
                () => provider.GetRequiredService<IOptions<RunResumptionOptions>>().Value);

            // Assert
            StringAssert.Contains(thrown.Message, "RunResumption:PendingRequeueWindow");
        }

        [TestMethod]
        public void AddConfigurations_MisspelledKey_FailsOptionsBinding()
        {
            // Retrieve
            using var provider = Build(new Dictionary<string, string> { ["RunResumption:PendingRequeueWindw"] = "01:00:00" });

            // Capture
            var thrown = Assert.ThrowsExactly<InvalidOperationException>(
                () => provider.GetRequiredService<IOptions<RunResumptionOptions>>().Value);

            // Assert
            StringAssert.Contains(thrown.Message, "PendingRequeueWindw");
        }

        private static ServiceProvider Build(Dictionary<string, string> values)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
            var services = new ServiceCollection();
            services.AddConfigurations(configuration);
            return services.BuildServiceProvider();
        }
    }
}
