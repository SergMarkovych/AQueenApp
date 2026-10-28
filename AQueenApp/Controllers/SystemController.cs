using AQueen.App.Business.SystemModel;
using Microsoft.AspNetCore.Mvc;

namespace AQueen.App.Controllers
{
    // AB#862: protected by the API-token fallback policy (AddApiTokenAuthentication).
    [ApiController]
    [Route("api/system")]
    public class SystemController(ISystemFacade systemFacade) : ControllerBase
    {
        // GET /api/system/model — the configured model provider, default model, host
        // and location, plus the fallback provider and the escalation delegate.
        [HttpGet("model")]
        public IActionResult GetModel()
        {
            var result = systemFacade.GetModel();
            return result.IsSuccess ? Ok(result.Value) : BadRequest(result.Error);
        }
    }
}
