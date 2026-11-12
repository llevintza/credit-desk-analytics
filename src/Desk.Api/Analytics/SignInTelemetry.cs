using System.Collections.Concurrent;
using Desk.Api.Audit;
using Desk.Api.Limits;
using Desk.Data.App;

namespace Desk.Api.Analytics;

/// <summary>
/// ADR-0034 §4 (#648): one <see cref="SignInEvent"/> per <c>POST /api/auth/login</c>, handed to the audit writer's
/// queue, so the login path never waits on the database. The response and the 401 timing floor don't change.
/// <list type="bullet">
/// <item>The account is stored as its key; an identifier that matched no account as the key of its normalised form,
/// never the raw value; the client address as its key. Nothing is recorded while <see cref="AnalyticsKeys"/> is off.</item>
/// <item>A rejected (429) login is sampled at one event per address per minute, with no subject: the body is never read.</item>
/// </list>
/// </summary>
public sealed class SignInTelemetry(AnalyticsKeys keys, CountryLookup countries, ClientAddress clients, AuditQueue queue, TimeProvider time)
{
    /// <summary>Sampling memory: above this many addresses, entries older than the window are dropped.</summary>
    internal const int MaxSampledAddresses = 10_000;
    internal static readonly TimeSpan RateLimitedWindow = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<long, long> _lastRateLimited = new();

    public bool Enabled => keys.Enabled;

    /// <summary>
    /// Records an attempt that reached the handler. <paramref name="accountId"/> is the matched account (null when the
    /// identifier matched none); <paramref name="normalisedIdentifier"/> is used only then, and only as its key.
    /// </summary>
    public void Record(HttpContext http, SignInOutcome outcome, Guid? accountId, string normalisedIdentifier)
    {
        if (!keys.Enabled) return;
        var subject = accountId is { } id ? keys.User(id) : keys.Identifier(normalisedIdentifier);
        Enqueue(http, outcome, subject, known: accountId is not null);
    }

    /// <summary>The login limiter's 429: at most one event per address per <see cref="RateLimitedWindow"/>.</summary>
    public void RateLimited(HttpContext http)
    {
        if (!keys.Enabled) return;
        var (address, addressKey) = Address(http);
        var now = time.GetTimestamp();
        var window = (long)(RateLimitedWindow.TotalSeconds * time.TimestampFrequency);
        var sampled = false;
        _lastRateLimited.AddOrUpdate(addressKey,
            _ => { sampled = true; return now; },
            (_, last) =>
            {
                if (now - last < window) { sampled = false; return last; }
                sampled = true;
                return now;
            });
        if (_lastRateLimited.Count > MaxSampledAddresses) Prune(now, window);
        if (sampled) Enqueue(http, SignInOutcome.RateLimited, subject: null, known: false, address, addressKey);
    }

    /// <summary>Addresses still being sampled (tests).</summary>
    internal int SampledAddresses => _lastRateLimited.Count;

    private void Prune(long now, long window)
    {
        foreach (var (key, last) in _lastRateLimited)
            if (now - last >= window) _lastRateLimited.TryRemove(new KeyValuePair<long, long>(key, last));
    }

    private void Enqueue(HttpContext http, SignInOutcome outcome, long? subject, bool known)
    {
        var (address, addressKey) = Address(http);
        Enqueue(http, outcome, subject, known, address, addressKey);
    }

    private void Enqueue(HttpContext http, SignInOutcome outcome, long? subject, bool known, System.Net.IPAddress? address, long addressKey) =>
        queue.Enqueue(new SignInEvent
        {
            At = time.GetUtcNow(),
            SubjectKey = subject,
            AddressKey = addressKey,
            Outcome = outcome,
            Known = known,
            Country = countries.Find(address),
            UaFamily = UserAgentFamily.Parse(http.Request.Headers.UserAgent.ToString()),
        });

    private (System.Net.IPAddress? Address, long Key) Address(HttpContext http)
    {
        var address = clients.AddressOf(http);
        return (address, keys.Address(ClientAddress.Key(address))!.Value);
    }
}
