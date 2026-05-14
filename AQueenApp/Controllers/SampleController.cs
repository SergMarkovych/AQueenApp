using AQueen.App.Business.Sample;
using AQueen.Messages;
using Microsoft.AspNetCore.Mvc;

namespace AQueen.App.Controllers
{
    // TODO: protect endpoints once an authentication scheme is wired in `ServiceExtensions.cs`.
    //       Then add `[Microsoft.AspNetCore.Authorization.Authorize]` here (or per-action).
    [ApiController]
    [Route("api/[controller]")]
    public class SampleController(ISampleFacade sampleFacade) : ControllerBase
    {
        [HttpGet("{guid}")]
        public async Task<IActionResult> GetSample(Guid guid)
        {
            var result = await sampleFacade.GetSample(guid).ConfigureAwait(false);
            return result.IsSuccess ? Ok(result.Value) : NotFound(result.Error);
        }

        [HttpGet("by-code/{code}")]
        public async Task<IActionResult> GetSampleByCode(string code)
        {
            var result = await sampleFacade.GetSampleByCode(code).ConfigureAwait(false);
            return result.IsSuccess ? Ok(result.Value) : NotFound(result.Error);
        }

        [HttpPost]
        public async Task<IActionResult> UpsertSample([FromBody] SampleMessage message)
        {
            var result = await sampleFacade.UpsertSample(message).ConfigureAwait(false);
            return result.IsSuccess ? Ok(result.Value) : BadRequest(result.Error);
        }

        [HttpDelete("{guid}")]
        public async Task<IActionResult> DeleteSample(Guid guid)
        {
            var result = await sampleFacade.DeleteSample(guid).ConfigureAwait(false);
            return result.IsSuccess ? NoContent() : NotFound(result.Error);
        }
    }
}
