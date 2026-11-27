namespace MultiCountryFxImporter.Core.Interfaces;

/// <summary>Last scheduled run date per Environment + Company (key "ENV|COMPANY").</summary>
public interface IWorkerRunStateStore
{
    Task<Dictionary<string, DateOnly>> ReadAsync(CancellationToken cancellationToken);

    Task WriteAsync(IReadOnlyDictionary<string, DateOnly> state, CancellationToken cancellationToken);
}
