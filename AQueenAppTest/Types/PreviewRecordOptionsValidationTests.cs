using AQueen.App.DependencyInjection;
using AQueen.Types.Configurations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Types
{
    // AB#915: PreviewRecords:Retention bounds how long a preview record is kept. Absent = 7 days;
    // zero, negative, over 365 days or misspelled fails startup.
    [TestClass]
    public class PreviewRecordOptionsValidationTests
    {
        [TestMethod]
        public void AddConfigurations_NoSection_DefaultsTheRetentionTo7Days()
        {
            // Arrange
            using var provider = Build([]);

            // Act
            provider.GetRequiredService<IStartupValidator>().Validate();
            var options = provider.GetRequiredService<IOptions<PreviewRecordOptions>>().Value;

            // Assert
            Assert.AreEqual(TimeSpan.FromDays(7), options.Retention);
        }

        [TestMethod]
        public void AddConfigurations_BindsTheRetention()
        {
            // Arrange
            using var provider = Build(new Dictionary<string, string> { ["PreviewRecords:Retention"] = "2.00:00:00" });

            // Act
            var options = provider.GetRequiredService<IOptions<PreviewRecordOptions>>().Value;

            // Assert
            Assert.AreEqual(TimeSpan.FromDays(2), options.Retention);
        }

        [TestMethod]
        [DataRow("00:00:00")]
        [DataRow("-1.00:00:00")]
        [DataRow("366.00:00:00")]
        public void AddConfigurations_RetentionOutOfRange_FailsStartup(string value)
        {
            // Arrange
            using var provider = Build(new Dictionary<string, string> { ["PreviewRecords:Retention"] = value });

            // Act
            var thrown = Assert.ThrowsExactly<OptionsValidationException>(
                () => provider.GetRequiredService<IStartupValidator>().Validate());

            // Assert
            StringAssert.Contains(thrown.Message, "PreviewRecords:Retention");
        }

        [TestMethod]
        public void AddConfigurations_MisspelledKey_FailsOptionsBinding()
        {
            // Arrange
            using var provider = Build(new Dictionary<string, string> { ["PreviewRecords:Retension"] = "1.00:00:00" });

            // Act
            var thrown = Assert.ThrowsExactly<InvalidOperationException>(
                () => provider.GetRequiredService<IOptions<PreviewRecordOptions>>().Value);

            // Assert
            StringAssert.Contains(thrown.Message, "Retension");
        }

        [TestMethod]
        public void Validate_TheUpperBound_IsAccepted()
        {
            // Arrange
            var options = new PreviewRecordOptions { Retention = PreviewRecordOptions.MaxRetention };

            // Act
            var error = PreviewRecordOptions.Validate(options);

            // Assert
            Assert.IsNull(error);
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
