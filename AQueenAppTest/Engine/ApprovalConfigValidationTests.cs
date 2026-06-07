using System.Collections.Generic;
using AQueen.App.DependencyInjection;
using AQueen.Types.Configurations;
using AQueen.Types.Enums;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#352 fail-loud guard: config binding maps enums by member name and silently
    // drops unrecognized values, so a typo in Approval:RequireApprovalForActionKinds
    // leaves the gate list empty and turns the human-approval safety gate OFF with no
    // error (fail-OPEN, verified live in AB#344). These tests drive the raw-string
    // validation seam (ServicesExtensions.ValidateApprovalActionKinds, invoked from
    // AddConfigurations) and confirm a bad value crashes startup while valid/empty
    // config binds cleanly.
    [TestClass]
    public class ApprovalConfigValidationTests
    {
        [TestMethod]
        public void Validate_UnrecognizedActionKind_ThrowsMentioningBadValue()
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["Approval:RequireApprovalForActionKinds:0"] = "edit_file",
                })
                .Build();

            var ex = Assert.ThrowsExactly<System.InvalidOperationException>(
                () => ServicesExtensions.ValidateApprovalActionKinds(configuration));

            StringAssert.Contains(ex.Message, "edit_file");
        }

        [TestMethod]
        public void Validate_NonsenseActionKind_ThrowsListingValidNames()
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["Approval:RequireApprovalForActionKinds:0"] = "nonsense",
                })
                .Build();

            var ex = Assert.ThrowsExactly<System.InvalidOperationException>(
                () => ServicesExtensions.ValidateApprovalActionKinds(configuration));

            StringAssert.Contains(ex.Message, "nonsense");
            StringAssert.Contains(ex.Message, nameof(ActionKind.EditFile));
        }

        [TestMethod]
        public void AddConfigurations_ValidActionKind_BindsAndDoesNotThrow()
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["Approval:RequireApprovalForActionKinds:0"] = "EditFile",
                })
                .Build();

            var services = new ServiceCollection();
            services.AddConfigurations(configuration);
            using var provider = services.BuildServiceProvider();

            var options = provider.GetRequiredService<IOptions<ApprovalOptions>>().Value;

            CollectionAssert.Contains(options.RequireApprovalForActionKinds, ActionKind.EditFile);
        }

        [TestMethod]
        public void AddConfigurations_EmptySection_DefaultOff_DoesNotThrow()
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>())
                .Build();

            var services = new ServiceCollection();
            services.AddConfigurations(configuration);
            using var provider = services.BuildServiceProvider();

            var options = provider.GetRequiredService<IOptions<ApprovalOptions>>().Value;

            Assert.AreEqual(0, options.RequireApprovalForActionKinds.Count);
        }
    }
}
