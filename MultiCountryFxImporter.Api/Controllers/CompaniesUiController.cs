using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MultiCountryFxImporter.Api.Controllers;

public class CompaniesUiController : Controller
{
    [HttpGet("/companies")]
    [Authorize(Roles = "Admin,PowerAdmin")]
    public IActionResult Index()
    {
        return View("~/Views/Companies/Index.cshtml");
    }
}
