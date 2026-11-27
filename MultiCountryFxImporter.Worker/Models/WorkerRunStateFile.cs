using System.Text.Json.Serialization;

namespace MultiCountryFxImporter.Worker.Models;

public sealed class WorkerRunStateFile
{
    public List<WorkerRunStateEntry> Entries { get; set; } = new();
}

public sealed class WorkerRunStateEntry
{
    public string Environment { get; set; } = string.Empty;
    public string Company { get; set; } = string.Empty;

    /// <summary>Legacy (state was kept per bank module); read only.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BankModule { get; set; }

    public string LastRunDate { get; set; } = string.Empty;
}
