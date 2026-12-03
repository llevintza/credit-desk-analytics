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
/// <item>R668-1 (#669): the sampling memory is capped at <see cref="MaxSampledAddresses"/>. Once it is full, a new
/// address triggers a prune of stale entries at most once per <see cref="RateLimitedWindow"/>; while it is still full of
/// fresh entries, new addresses are not sampled, only counted, so a distributed flood costs O(1) per 429.</item>
/// <item>R682-2 (#685): the skips are logged as a warning on the first and then every <see cref="SkipLogEvery"/>th, so
/// an unrecorded flood shows in the logs without flooding them. Counts only: no address, key or identifier.</item>
/// </list>
/// </summary>
public sealed class SignInTelemetry(
    AnalyticsKeys keys, CountryLookup countries, ClientAddress clients, AuditQueue queue, TimeProvider time, ILogger<SignInTelemetry> logger)
{
    /// <summary>Sampling memory cap: at this many addresses, stale entries are pruned (once per window) or new ones skipped.</summary>
    internal const int MaxSampledAddresses = 10_000;
    internal static readonly TimeSpan RateLimitedWindow = TimeSpan.FromMinutes(1);
    /// <summary>One skip warning per this many skipped 429s (the first skip logs too), as AccessAlertEvaluator logs its drops.</summary>
    internal const int SkipLogEvery = 1_000;

    private readonly ConcurrentDictionary<long, long> _lastRateLimited = new();
    private readonly Lock _pruneGate = new();
    private long _nextPrune = time.GetTimestamp(); // guarded by _pruneGate: the first prune may run at once
    private long _skipped;
    private long _prunes;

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
        if (!_lastRateLimited.ContainsKey(addressKey) && _lastRateLimited.Count >= MaxSampledAddresses)
        {
            PruneIfDue(now, window);
            if (_lastRateLimited.Count >= MaxSampledAddresses)
            {
                var skipped = Interlocked.Increment(ref _skipped); // full of fresh entries: not sampled, only counted
                if (skipped % SkipLogEvery == 1)
                    logger.LogWarning(
                        "Sign-in sampling memory is full ({Sampled} addresses): {Skipped} rate-limited sign-ins not sampled since start.",
                        _lastRateLimited.Count, skipped);
                return;
            }
        }
        var sampled = false;
        _lastRateLimited.AddOrUpdate(addressKey,
            _ => { sampled = true; return now; },
            (_, last) =>
            {
                if (now - last < window) { sampled = false; return last; }
                sampled = true;
                return now;
            });
        if (sampled) Enqueue(http, SignInOutcome.RateLimited, subject: null, known: false, address, addressKey);
    }

    /// <summary>Addresses still being sampled (tests).</summary>
    internal int SampledAddresses => _lastRateLimited.Count;

    /// <summary>429s from new addresses not sampled because the memory was full of fresh entries.</summary>
    internal long SkippedRateLimited => Interlocked.Read(ref _skipped);

    /// <summary>Prunes of the sampling memory so far (tests).</summary>
    internal long Prunes => Interlocked.Read(ref _prunes);

    /// <summary>At most one prune per window: under a flood of fresh addresses a prune frees nothing, so it isn't repeated.</summary>
    private void PruneIfDue(long now, long window)
    {
        lock (_pruneGate) // taken only on a full map with a new address; at most one O(n) prune per window runs under it
        {
            if (now < _nextPrune) return;
            _nextPrune = now + window;
            Interlocked.Increment(ref _prunes);
            Prune(now, window);
        }
    }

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
