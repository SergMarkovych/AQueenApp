using AQueen.App.DependencyInjection;
using AQueen.Types.Configurations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Types
{
    // AB#806: InboxConsumer:ProgressIntervalSeconds defaults to 60, 0 disables the
    // progress pings, and a negative value fails options validation (bound with
    // ValidateOnStart when the inbox consumer is enabled).
    [TestClass]
    public class InboxConsumerOptionsValidationTests
    {
        [TestMethod]
        public void ProgressInterval_DefaultsTo60Seconds()
        {
            // Retrieve
            var options = new InboxConsumerOptions();

            // Capture
            var interval = options.ProgressIntervalSeconds;

            // Assert
            Assert.AreEqual(60, interval);
        }

        [TestMethod]
        [DataRow(0)]
        [DataRow(60)]
        public void Validate_NonNegativeInterval_IsValid(int seconds)
        {
            // Retrieve
            var options = new InboxConsumerOptions { ProgressIntervalSeconds = seconds };

            // Capture
            var error = InboxConsumerOptions.Validate(options);

            // Assert
            Assert.IsNull(error);
        }

        [TestMethod]
        public void Validate_NegativeInterval_NamesTheSetting()
        {
            // Retrieve
            var options = new InboxConsumerOptions { ProgressIntervalSeconds = -1 };

            // Capture
            var error = InboxConsumerOptions.Validate(options);

            // Assert
            Assert.IsNotNull(error);
            StringAssert.Contains(error, "InboxConsumer:ProgressIntervalSeconds");
        }

        [TestMethod]
        public void ReceiptRetention_DefaultsTo7Days()
        {
            // Retrieve
            var options = new InboxConsumerOptions();

            // Capture
            var days = options.ReceiptRetentionDays;

            // Assert
            Assert.AreEqual(7, days);
        }

        [TestMethod]
        [DataRow(0)]
        [DataRow(-1)]
        public void Validate_ReceiptRetentionBelowOneDay_NamesTheSetting(int days)
        {
            // Retrieve
            var options = new InboxConsumerOptions { ReceiptRetentionDays = days };

            // Capture
            var error = InboxConsumerOptions.Validate(options);

            // Assert
            Assert.IsNotNull(error);
            StringAssert.Contains(error, "InboxConsumer:ReceiptRetentionDays");
        }

        [TestMethod]
        public void AddInboxConsumer_NegativeInterval_FailsOptionsValidation()
        {
            // Retrieve — an enabled inbox consumer configured with a negative interval.
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["InboxConsumer:Enabled"] = "true",
                    ["InboxConsumer:ProgressIntervalSeconds"] = "-5",
                })
                .Build();
            var services = new ServiceCollection();
            services.Configure<InboxConsumerOptions>(configuration.GetSection(InboxConsumerOptions.SectionName));
            services.AddInboxConsumer(configuration);
            using var provider = services.BuildServiceProvider();

            // Capture
            var thrown = Assert.ThrowsExactly<OptionsValidationException>(
                () => provider.GetRequiredService<IOptions<InboxConsumerOptions>>().Value);

            // Assert
            StringAssert.Contains(thrown.Message, "ProgressIntervalSeconds");
        }
    }
}
