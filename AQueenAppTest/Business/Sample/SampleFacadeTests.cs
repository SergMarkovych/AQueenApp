using AQueen.App.Business.Sample;
using AQueen.Messages;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Business.Sample
{
    [TestClass]
    public class SampleFacadeTests : TestAuthenticationBase
    {
        private ISampleFacade _facade;

        [TestInitialize]
        public void InitializeFacade()
        {
            _facade = _serviceHelper.GetRequiredService<ISampleFacade>();
        }

        [TestMethod]
        public async Task GetSample_NonExistentGuid_ReturnsError()
        {
            var result = await _facade.GetSample(Guid.NewGuid()).ConfigureAwait(false);

            Assert.IsNotNull(result, "Facade should always return a result envelope.");
            Assert.IsFalse(result.IsSuccess,
                $"Expected error for non-existent guid; got IsSuccess={result.IsSuccess}.");
        }

        [TestMethod]
        public async Task UpsertSample_NullMessage_ReturnsError()
        {
            var result = await _facade.UpsertSample(null).ConfigureAwait(false);

            Assert.IsNotNull(result, "Facade should always return a result envelope.");
            Assert.IsFalse(result.IsSuccess,
                $"Expected error for null input; got IsSuccess={result.IsSuccess}.");
        }

        [TestMethod]
        public async Task UpsertSample_InsertThenRetrieve_ReturnsSameRecord()
        {
            string code = $"sample-{Guid.NewGuid():N}"[..30];
            var upsertResult = await _facade.UpsertSample(new SampleMessage
            {
                Code = code,
                Description = "Created by SampleFacadeTests",
            }).ConfigureAwait(false);

            Assert.IsTrue(upsertResult.IsSuccess,
                $"Upsert should succeed; got IsSuccess={upsertResult.IsSuccess}.");

            var getResult = await _facade.GetSampleByCode(code).ConfigureAwait(false);

            Assert.IsTrue(getResult.IsSuccess,
                $"Retrieval should succeed; got IsSuccess={getResult.IsSuccess}.");
            Assert.AreEqual(upsertResult.Value.Guid, getResult.Value.Guid,
                $"Retrieved Guid {getResult.Value.Guid} should match inserted Guid {upsertResult.Value.Guid}.");
            Assert.AreEqual(code, getResult.Value.Code,
                $"Retrieved Code '{getResult.Value.Code}' should match inserted Code '{code}'.");

            await _facade.DeleteSample(upsertResult.Value.Guid).ConfigureAwait(false);
        }
    }
}
