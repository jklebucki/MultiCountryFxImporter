using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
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
    private readonly CurrencyRatesApiOptions _apiOptions;

    public ImportsController(
        ICurrencyRatesImportService importService,
        IImportHistoryStore historyStore,
        IOptions<CurrencyRatesApiOptions> apiOptions)
    {
        _importService = importService;
        _historyStore = historyStore;
        _apiOptions = apiOptions.Value;
    }

    [HttpPost]
    [Authorize(Roles = "Admin,PowerAdmin")]
    public async Task<IActionResult> Run([FromBody] ManualImportRequest request, CancellationToken cancellationToken)
    {
        var environment = _apiOptions.FindEnvironment(request.Environment);
        if (environment is null)
        {
            return BadRequest(new { message = $"Environment '{request.Environment}' is not configured." });
        }

        var result = await _importService.RunAsync(
            new ImportRunRequest
            {
                Environment = environment,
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
