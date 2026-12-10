using BinBack.Core.Platform;

namespace BinBack.App.Services;

/// <summary>Result of one restore point attempt; <paramref name="Note"/> = reason if not <see cref="RestorePointResult.Created"/>.</summary>
public sealed record RestorePointOutcome(RestorePointResult Result, string? Note);

/// <summary>Seam over <see cref="RestorePointService.TryCreateAsync"/> (never on the UI thread, never throws).</summary>
public interface IRestorePointCreator
{
    Task<RestorePointOutcome> CreateAsync(string description);
}
