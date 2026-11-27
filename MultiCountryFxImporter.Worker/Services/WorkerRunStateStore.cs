using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Options;
using MultiCountryFxImporter.Worker.Models;

namespace MultiCountryFxImporter.Worker.Services;

/// <summary>
/// Persists the last scheduled run date per Environment + Company (worker-run-state.json).
/// Older files keyed by Environment + Company + BankModule are read and collapsed to the new key.
/// </summary>
public class WorkerRunStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _path;

    public WorkerRunStateStore(IOptions<WorkerScheduleConfigOptions> options, IHostEnvironment environment)
    {
        var configuredPath = options.Value.Path ?? "worker-schedule.json";
        var schedulePath = Path.IsPathRooted(configuredPath)
            ? configuredPath
            : Path.Combine(environment.ContentRootPath, configuredPath);
        schedulePath = Path.GetFullPath(schedulePath);
        var directory = Path.GetDirectoryName(schedulePath) ?? environment.ContentRootPath;
        _path = Path.Combine(directory, "worker-run-state.json");
    }

    public static string BuildKey(string environment, string company)
        => string.Join("|", environment.Trim().ToUpperInvariant(), company.Trim().ToUpperInvariant());

    public async Task<Dictionary<string, DateOnly>> ReadAsync(CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, DateOnly>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(_path))
        {
            return result;
        }

        var content = await File.ReadAllTextAsync(_path, cancellationToken);
        if (string.IsNullOrWhiteSpace(content))
        {
            return result;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<WorkerRunStateFile>(content, JsonOptions);
            foreach (var entry in parsed?.Entries ?? new List<WorkerRunStateEntry>())
            {
                if (string.IsNullOrWhiteSpace(entry.Environment) || string.IsNullOrWhiteSpace(entry.Company))
                {
                    continue;
                }

                if (!DateOnly.TryParseExact(entry.LastRunDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                {
                    continue;
                }

                // Legacy entries may exist per bank module; keep the latest date per Environment + Company.
                var key = BuildKey(entry.Environment, entry.Company);
                if (!result.TryGetValue(key, out var existing) || existing < date)
                {
                    result[key] = date;
                }
            }
        }
        catch (JsonException)
        {
            return new Dictionary<string, DateOnly>(StringComparer.OrdinalIgnoreCase);
        }

        return result;
    }

    public async Task WriteAsync(IReadOnlyDictionary<string, DateOnly> state, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var entries = new List<WorkerRunStateEntry>();
        foreach (var (key, date) in state)
        {
            var parts = key.Split('|');
            if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]))
            {
                continue;
            }

            entries.Add(new WorkerRunStateEntry
            {
                Environment = parts[0],
                Company = parts[1],
                LastRunDate = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            });
        }

        var content = JsonSerializer.Serialize(new WorkerRunStateFile { Entries = entries }, JsonOptions);
        var tempPath = _path + ".tmp";
        await File.WriteAllTextAsync(tempPath, content, cancellationToken);
        File.Move(tempPath, _path, true);
    }
}
