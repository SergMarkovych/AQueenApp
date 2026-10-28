using AQueen.App.Business.SystemModel;
using Microsoft.AspNetCore.Mvc;

namespace AQueen.App.Controllers
{
    // TODO: protect endpoints once an authentication scheme is wired in
    //       ServiceExtensions.cs, then add [Authorize] here.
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

        // GET /api/system/limits — AB#857: the cost, time and step limits a run started now
        // gets, and per mode a typical cost when there are enough finished runs to say.
        [HttpGet("limits")]
        public IActionResult GetLimits()
        {
            var result = systemFacade.GetLimits();
            return result.IsSuccess ? Ok(result.Value) : BadRequest(result.Error);
        }
    }
}
