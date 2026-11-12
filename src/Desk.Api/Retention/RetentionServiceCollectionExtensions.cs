namespace Desk.Api.Retention;

/// <summary>Registration for the shared idle retention purge (ADR-0022 amendments 2026-11-11, #654).</summary>
public static class RetentionServiceCollectionExtensions
{
    /// <summary>
    /// Registers <typeparamref name="TSlot"/> as a singleton and as one more <see cref="IRetentionSlot"/> on the idle
    /// timer (the same instance, so on-write purges and the timer share its slot). The timer runs slots in this
    /// registration order.
    /// </summary>
    public static IServiceCollection AddRetentionSlot<TSlot>(this IServiceCollection services) where TSlot : class, IRetentionSlot
    {
        services.AddSingleton<TSlot>();
        services.AddSingleton<IRetentionSlot>(sp => sp.GetRequiredService<TSlot>());
        return services;
    }

    /// <summary>The one idle <see cref="RetentionPurgeTimer"/> and its <see cref="RetentionNudge"/>.</summary>
    public static IServiceCollection AddRetentionPurgeTimer(this IServiceCollection services)
    {
        services.AddSingleton<RetentionNudge>();
        services.AddHostedService<RetentionPurgeTimer>();
        return services;
    }
}
