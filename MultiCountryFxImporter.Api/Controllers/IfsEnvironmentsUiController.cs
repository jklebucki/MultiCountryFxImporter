using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MultiCountryFxImporter.Api.Controllers;

public class IfsEnvironmentsUiController : Controller
{
    [HttpGet("/environments")]
    [Authorize(Roles = "Admin,PowerAdmin")]
    public IActionResult Index()
    {
        return View("~/Views/Environments/Index.cshtml");
    }
}
