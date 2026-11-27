using Microsoft.AspNetCore.Mvc;
using MultiCountryFxImporter.Core.Models;

namespace MultiCountryFxImporter.Api.Controllers;

internal static class ImportResultHttp
{
    /// <summary>400 for validation errors, 502 when IFS or the bank failed, otherwise 200 (incl. NoData and partial results).</summary>
    public static IActionResult ToActionResult(this ControllerBase controller, ImportRunResult result)
        => result.FailureKind switch
        {
            ImportFailureKind.Validation => controller.BadRequest(result),
            ImportFailureKind.None => controller.Ok(result),
            _ => controller.StatusCode(StatusCodes.Status502BadGateway, result)
        };
}
