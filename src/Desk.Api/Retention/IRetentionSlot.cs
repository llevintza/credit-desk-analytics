using Desk.Data.App;

namespace Desk.Api.Retention;

/// <summary>
/// One retention purge on the shared idle <see cref="RetentionPurgeTimer"/> (ADR-0022 amendments 2026-11-11 and #654):
/// its own 24 h slot, its own clock-only due check and its own purge. Register one with
/// <see cref="RetentionServiceCollectionExtensions.AddRetentionSlot{TSlot}"/>; the timer needs no other change.
/// </summary>
public interface IRetentionSlot
{
    /// <summary>
    /// How the timer's failure warning names this purge (<c>"{Name} retention purge failed …"</c>), for example
    /// <c>"Audit"</c>.
    /// </summary>
    string Name { get; }

    /// <summary>Whether this purge is due now. A clock read only: never the database, never a context.</summary>
    bool IsDue { get; }

    /// <summary>
    /// Runs this purge from the idle timer on <paramref name="db"/>: the slot is claimed even when it isn't due (a
    /// forced claim, so every slot stays in phase with the one that was due), with no time budget, and the result is
    /// logged to <paramref name="logger"/>. Returns <c>false</c> without touching the database when the slot couldn't
    /// be claimed because a purge of this kind is already in flight (<see cref="RetentionClaim"/>, R652-1). With
    /// <paramref name="releaseOnFailure"/>, a failure gives the slot back so the next check retries it. Throws on failure.
    /// </summary>
    Task<bool> PurgeOnTimerAsync(AppDbContext db, bool releaseOnFailure, ILogger logger, CancellationToken ct);
}
