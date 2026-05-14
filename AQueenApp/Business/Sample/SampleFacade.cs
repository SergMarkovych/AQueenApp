using AQueen.App.Constants;
using AQueen.App.Data;
using AQueen.App.Types;
using AQueen.Messages;
using Microsoft.Extensions.Logging;

namespace AQueen.App.Business.Sample
{
    public class SampleFacade(
        ISampleRepository sampleRepository,
        ILogger<SampleFacade> logger) : ISampleFacade
    {
        public async Task<Result<SampleMessage>> GetSample(Guid guid)
        {
            var sample = await sampleRepository.GetSample(guid).ConfigureAwait(false);
            if (sample == null)
            {
                logger.LogInformation("Sample not found for guid {Guid}", guid);
                return Result<SampleMessage>.Fail("ERRSMP001", ErrorMessages.GenericError);
            }

            return Result<SampleMessage>.Ok(Map(sample));
        }

        public async Task<Result<SampleMessage>> GetSampleByCode(string code)
        {
            if (string.IsNullOrWhiteSpace(code))
            {
                return Result<SampleMessage>.Fail("ERRSMP002", ErrorMessages.GenericError);
            }

            var sample = await sampleRepository.GetSampleByCode(code).ConfigureAwait(false);
            if (sample == null)
            {
                return Result<SampleMessage>.Fail("ERRSMP003", ErrorMessages.GenericError);
            }

            return Result<SampleMessage>.Ok(Map(sample));
        }

        public async Task<Result<SampleMessage>> UpsertSample(SampleMessage message)
        {
            if (message == null || string.IsNullOrWhiteSpace(message.Code))
            {
                return Result<SampleMessage>.Fail("ERRSMP004", ErrorMessages.GenericError);
            }

            var existing = await sampleRepository.GetSampleByCode(message.Code).ConfigureAwait(false);
            Types.Sample saved;
            if (existing == null)
            {
                saved = await sampleRepository.InsertSample(new Types.Sample
                {
                    Code = message.Code,
                    Description = message.Description,
                }).ConfigureAwait(false);
            }
            else
            {
                existing.Description = message.Description;
                saved = await sampleRepository.UpdateSample(existing).ConfigureAwait(false);
            }

            return Result<SampleMessage>.Ok(Map(saved));
        }

        public async Task<Result> DeleteSample(Guid guid)
        {
            bool deleted = await sampleRepository.DeleteSample(guid).ConfigureAwait(false);
            if (!deleted)
            {
                logger.LogInformation("Sample to delete was not found {Guid}", guid);
                return Result.Fail("ERRSMP005", ErrorMessages.GenericError);
            }

            return Result.Ok();
        }

        private static SampleMessage Map(Types.Sample sample) => new()
        {
            Guid = sample.Guid.GetValueOrDefault(),
            Code = sample.Code,
            Description = sample.Description,
        };
    }
}
