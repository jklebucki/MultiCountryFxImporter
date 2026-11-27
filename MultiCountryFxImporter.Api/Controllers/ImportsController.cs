using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MultiCountryFxImporter.Core.Interfaces;
using MultiCountryFxImporter.Core.Models;

namespace MultiCountryFxImporter.Api.Controllers;

/// <summary>
/// Manual import: one endpoint for every company. The bank and the IFS parameters come from the company profile.
/// </summary>
[ApiController]
[Route("api/imports")]
[Authorize]
public class ImportsController : ControllerBase
{
    private readonly ICurrencyRatesImportService _importService;
    private readonly IImportHistoryStore _historyStore;

    public ImportsController(ICurrencyRatesImportService importService, IImportHistoryStore historyStore)
    {
        _importService = importService;
        _historyStore = historyStore;
    }

    [HttpPost]
    [Authorize(Roles = "Admin,PowerAdmin")]
    public async Task<IActionResult> Run([FromBody] ManualImportRequest request, CancellationToken cancellationToken)
    {
        // The import service validates the environment (configured + enabled) and the company profile.
        var result = await _importService.RunAsync(
            new ImportRunRequest
            {
                Environment = request.Environment,
                Company = request.Company,
                Mode = request.Mode,
                From = request.From,
                To = request.Mode == ImportMode.Date ? request.From : request.To,
                DryRun = request.DryRun,
                Trigger = ImportTrigger.Manual,
                User = User.Identity?.Name
            },
            cancellationToken);

        return this.ToActionResult(result);
    }

    [HttpGet("history")]
    public async Task<ActionResult<IReadOnlyList<ImportHistoryEntry>>> History(
        [FromQuery] string? company,
        [FromQuery] int take = 20,
        CancellationToken cancellationToken = default)
        => Ok(await _historyStore.GetRecentAsync(company, take, cancellationToken));
}

public sealed class ManualImportRequest
{
    public string Environment { get; set; } = string.Empty;
    public string Company { get; set; } = string.Empty;
    public ImportMode Mode { get; set; } = ImportMode.Current;
    public DateOnly? From { get; set; }
    public DateOnly? To { get; set; }
    public bool DryRun { get; set; }
}
