using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MultiCountryFxImporter.Api.Controllers;

public class ImportUiController : Controller
{
    [HttpGet("/import")]
    [Authorize(Roles = "Admin,PowerAdmin")]
    public IActionResult Index()
    {
        return View("~/Views/Import/Index.cshtml");
    }
}
