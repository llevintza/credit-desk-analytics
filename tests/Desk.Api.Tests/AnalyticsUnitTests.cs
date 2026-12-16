using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Desk.Api.Analytics;
using Desk.Api.Audit;
using Desk.Api.Limits;
using Desk.Data.App;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Desk.Api.Tests;

/// <summary>ADR-0034 (#648) without a database: the key service, the settings, the user-agent table, the GeoIP lookup and the sampling.</summary>
public sealed class AnalyticsUnitTests
{
    private static readonly string Secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    internal static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    internal static AnalyticsKeys Keys(string? secret = null, string? previous = null, ILogger<AnalyticsKeys>? logger = null) =>
        new(Config((AnalyticsKeys.SecretKey, secret ?? Secret), (AnalyticsKeys.PreviousSecretKey, previous)), logger ?? NullLogger<AnalyticsKeys>.Instance);

    // ---- AnalyticsKeys (ADR-0034 §1) ----

    [Fact]
    public void Keys_are_the_first_64_bits_of_the_prefixed_hmac()
    {
        var keys = Keys();
        var id = Guid.NewGuid();
        var mac = HMACSHA256.HashData(Convert.FromBase64String(Secret), Encoding.UTF8.GetBytes("desk.user.v1:" + id.ToString("D")));
        var expected = System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(mac);
        Assert.Equal(expected, keys.User(id));
        Assert.Equal(Convert.ToHexStringLower(mac[..8]), AnalyticsKeys.Hex(expected));
    }

    [Fact]
    public void The_namespaces_never_share_a_key_for_the_same_text()
    {
        var keys = Keys();
        var id = Guid.NewGuid();
        var text = id.ToString("D");
        long?[] all = [keys.User(id), keys.Identifier(text), keys.Address(text)];
        Assert.Equal(3, all.Distinct().Count());
    }

    [Fact]
    public void Ten_thousand_user_ids_give_ten_thousand_distinct_keys()
    {
        // ADR-0034 §1's collision check: 64 bits at 10,000 users is p ≈ 2.7e-12.
        var keys = Keys();
        var set = new HashSet<long>();
        for (var i = 0; i < 10_000; i++) Assert.True(set.Add(keys.User(Guid.NewGuid())!.Value));
    }

    [Fact]
    public void Hex_is_16_lowercase_characters_and_the_label_is_its_first_six()
    {
        Assert.Equal("0000000000000001", AnalyticsKeys.Hex(1));
        Assert.Equal("ffffffffffffffff", AnalyticsKeys.Hex(-1));
        Assert.Equal("8000000000000000", AnalyticsKeys.Hex(long.MinValue));
        Assert.Equal("u-3f9a2c", AnalyticsKeys.Label(0x3f9a2c0011223344));
        Assert.Matches("^[0-9a-f]{16}$", AnalyticsKeys.Hex(Keys().User(Guid.NewGuid())!.Value));
    }

    [Fact]
    public void Unset_turns_the_keys_off_with_one_warning()
    {
        var logger = new ListLogger<AnalyticsKeys>();
        var keys = new AnalyticsKeys(Config(), logger);
        Assert.False(keys.Enabled);
        Assert.False(keys.HasPrevious);
        Assert.Null(keys.User(Guid.NewGuid()));
        Assert.Null(keys.Identifier("X"));
        Assert.Null(keys.Address("1.2.3.4"));
        Assert.Single(logger.Lines, l => l.Level == LogLevel.Warning && l.Text.Contains(AnalyticsKeys.SecretKey));
    }

    [Theory]
    [InlineData("c2hvcnQ=")] // "short": 5 bytes
    [InlineData("not base64 at all!")]
    public void A_short_or_malformed_secret_stops_start_up_naming_only_the_variable(string value)
    {
        var e = Assert.Throws<InvalidOperationException>(() => Keys(secret: value));
        Assert.StartsWith(AnalyticsKeys.SecretKey, e.Message);
        Assert.DoesNotContain(value, e.Message);
        var p = Assert.Throws<InvalidOperationException>(() => Keys(previous: value));
        Assert.StartsWith(AnalyticsKeys.PreviousSecretKey, p.Message);
    }

    [Fact]
    public void The_previous_secret_resolves_old_keys_after_a_rotation()
    {
        var old = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
        var id = Guid.NewGuid();
        var rotated = Keys(previous: old);
        Assert.True(rotated.HasPrevious);
        Assert.Equal(Keys(secret: old).User(id), rotated.PreviousUser(id));
        Assert.NotEqual(rotated.User(id), rotated.PreviousUser(id));
        Assert.Null(Keys().PreviousUser(id));
    }

    // ---- AnalyticsOptions (ADR-0034 §2) ----

    [Fact]
    public void Nothing_set_is_inert_and_silent()
    {
        var logger = new ListLogger<AnalyticsOptions>();
        var o = new AnalyticsOptions(Config(), logger);
        Assert.Equal(new AnalyticsHealth(null, false), o.Health);
        Assert.Empty(logger.Lines);
    }

    [Fact]
    public void The_umami_id_must_be_a_uuid_and_is_served_lower_case()
    {
        var ok = new AnalyticsOptions(Config((AnalyticsOptions.UmamiWebsiteIdKey, " 0A0B0C0D-1111-2222-3333-444455556666 ")), NullLogger<AnalyticsOptions>.Instance);
        Assert.Equal("0a0b0c0d-1111-2222-3333-444455556666", ok.UmamiWebsiteId);

        var logger = new ListLogger<AnalyticsOptions>();
        var bad = new AnalyticsOptions(Config((AnalyticsOptions.UmamiWebsiteIdKey, "my-site")), logger);
        Assert.Null(bad.UmamiWebsiteId);
        Assert.Single(logger.Lines, l => l.Level == LogLevel.Warning && !l.Text.Contains("my-site"));
    }

    [Theory]
    [InlineData("G-ABC123XYZ", "s3cr3t-value", true)]
    [InlineData("G-ABC123XYZ", null, false)]
    [InlineData(null, "s3cr3t-value", false)]
    [InlineData("UA-1234-5", "s3cr3t-value", false)]
    public void Ga_is_on_only_with_both_values_and_a_ga4_id(string? id, string? secret, bool on)
    {
        var logger = new ListLogger<AnalyticsOptions>();
        var o = new AnalyticsOptions(Config((AnalyticsOptions.GaMeasurementIdKey, id), (AnalyticsOptions.GaApiSecretKey, secret)), logger);
        Assert.Equal(on, o.GaEnabled);
        Assert.Equal(on, o.Health.GaEnabled);
        Assert.Equal(on ? secret : null, o.GaApiSecret);
        Assert.Equal(on ? 0 : 1, logger.Lines.Count(l => l.Level == LogLevel.Warning));
        Assert.All(logger.Lines, l => Assert.DoesNotContain("s3cr3t", l.Text));
    }

    // ---- UserAgentFamily (ADR-0034 §4) ----

    [Theory]
    [InlineData("Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36", "Chrome/macOS")]
    [InlineData("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36 Edg/131.0.0.0", "Edge/Windows")]
    [InlineData("Mozilla/5.0 (X11; Linux x86_64; rv:133.0) Gecko/20100101 Firefox/133.0", "Firefox/Linux")]
    [InlineData("Mozilla/5.0 (iPhone; CPU iPhone OS 18_1 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.1 Mobile/15E148 Safari/604.1", "Safari/iOS")]
    [InlineData("Mozilla/5.0 (Linux; Android 14; Pixel 8) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Mobile Safari/537.36", "Chrome/Android")]
    [InlineData("Mozilla/5.0 (X11; CrOS x86_64 14541.0.0) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36 OPR/115.0", "Opera/ChromeOS")]
    [InlineData("curl/8.4.0", "Other/Other")]
    [InlineData("", "Other/Other")]
    [InlineData(null, "Other/Other")]
    public void The_user_agent_becomes_a_family_never_a_version(string? ua, string family)
    {
        var parsed = UserAgentFamily.Parse(ua);
        Assert.Equal(family, parsed);
        Assert.True(parsed.Length <= SignInEvent.UaFamilyMaxLength);
        Assert.DoesNotMatch("[0-9]", parsed);
    }

    // ---- CountryLookup (ADR-0034 §7) ----

    [Fact]
    public void Without_a_file_every_country_is_unknown_logged_once()
    {
        var logger = new ListLogger<CountryLookup>();
        using var lookup = new CountryLookup(Config(), logger);
        Assert.Null(lookup.Find(IPAddress.Parse("1.2.3.4")));
        Assert.Null(lookup.Find(IPAddress.Parse("5.6.7.8")));
        Assert.Null(lookup.Find(null));
        Assert.False(lookup.Available);
        Assert.Single(logger.Lines);
    }

    [Fact]
    public void A_missing_or_unreadable_file_is_unknown_with_one_warning()
    {
        var dir = Directory.CreateTempSubdirectory("geoip-");
        try
        {
            var garbage = Path.Combine(dir.FullName, "garbage.mmdb");
            File.WriteAllBytes(garbage, RandomNumberGenerator.GetBytes(256));
            foreach (var path in new[] { Path.Combine(dir.FullName, "absent.mmdb"), garbage })
            {
                var logger = new ListLogger<CountryLookup>();
                using var lookup = new CountryLookup(Config((CountryLookup.PathKey, path)), logger);
                Assert.Null(lookup.Find(IPAddress.Parse("1.2.3.4")));
                Assert.Null(lookup.Find(IPAddress.Parse("1.2.3.5")));
                Assert.Single(logger.Lines, l => l.Level == LogLevel.Warning && !l.Text.Contains(dir.FullName));
            }
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void A_db_ip_country_file_gives_the_upper_case_iso_code()
    {
        var dir = Directory.CreateTempSubdirectory("geoip-");
        try
        {
            var path = Path.Combine(dir.FullName, "dbip-country-lite.mmdb");
            File.WriteAllBytes(path, TinyMmdb.Country([1, 2, 3, 0], 24, "us"));
            using var lookup = new CountryLookup(Config((CountryLookup.PathKey, path)), NullLogger<CountryLookup>.Instance);
            Assert.Equal("US", lookup.Find(IPAddress.Parse("1.2.3.200")));
            Assert.Equal("US", lookup.Find(IPAddress.Parse("::ffff:1.2.3.4"))); // IPv4-mapped is the IPv4 client
            Assert.Null(lookup.Find(IPAddress.Parse("1.2.4.1")));
            Assert.True(lookup.Available);

            var odd = Path.Combine(dir.FullName, "odd.mmdb");
            File.WriteAllBytes(odd, TinyMmdb.Country([1, 2, 3, 0], 24, "U1"));
            using var oddLookup = new CountryLookup(Config((CountryLookup.PathKey, odd)), NullLogger<CountryLookup>.Instance);
            Assert.Null(oddLookup.Find(IPAddress.Parse("1.2.3.4"))); // not two letters: unknown

            var damaged = Path.Combine(dir.FullName, "damaged.mmdb");
            File.WriteAllBytes(damaged, TinyMmdb.Damaged([1, 2, 3, 0], 24));
            using var damagedLookup = new CountryLookup(Config((CountryLookup.PathKey, damaged)), NullLogger<CountryLookup>.Instance);
            Assert.Null(damagedLookup.Find(IPAddress.Parse("1.2.3.4"))); // a damaged record: unknown, no exception
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    // ---- SignInTelemetry sampling (ADR-0034 §4) ----

    private static HttpContext From(string ip, string? ua = null)
    {
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        if (ua is not null) http.Request.Headers.UserAgent = ua;
        return http;
    }

    private static List<SignInEvent> Drain(AuditQueue queue)
    {
        var list = new List<SignInEvent>();
        while (queue.Reader.TryRead(out var item)) if (item.SignIn is { } e) list.Add(e);
        return list;
    }

    private static (SignInTelemetry Telemetry, AuditQueue Queue, FakeTimeProvider Time) Telemetry(
        AnalyticsKeys? keys = null, ILogger<SignInTelemetry>? logger = null)
    {
        var time = new FakeTimeProvider(PostgresApiFactory.Start);
        var queue = new AuditQueue(capacity: 2 * SignInTelemetry.MaxSampledAddresses);
        var countries = new CountryLookup(Config(), NullLogger<CountryLookup>.Instance);
        var telemetry = new SignInTelemetry(keys ?? Keys(), countries, new ClientAddress(behindProxy: false), queue, time,
            logger ?? NullLogger<SignInTelemetry>.Instance);
        return (telemetry, queue, time);
    }

    [Fact]
    public void Rate_limited_attempts_are_sampled_once_per_address_per_minute()
    {
        var (telemetry, queue, time) = Telemetry();
        for (var i = 0; i < 5; i++) telemetry.RateLimited(From("203.0.113.9", "Mozilla/5.0 (X11; Linux x86_64) Firefox/133.0"));
        telemetry.RateLimited(From("203.0.113.10"));
        var first = Drain(queue);
        Assert.Equal(2, first.Count);
        Assert.All(first, e =>
        {
            Assert.Equal(SignInOutcome.RateLimited, e.Outcome);
            Assert.Null(e.SubjectKey);
            Assert.False(e.Known);
        });
        Assert.Equal("Firefox/Linux", first[0].UaFamily);

        time.Advance(TimeSpan.FromSeconds(59));
        telemetry.RateLimited(From("203.0.113.9"));
        Assert.Empty(Drain(queue));
        time.Advance(TimeSpan.FromSeconds(1));
        telemetry.RateLimited(From("203.0.113.9"));
        Assert.Single(Drain(queue));
    }

    [Fact]
    public void The_sampling_memory_is_pruned_past_its_bound()
    {
        var (telemetry, queue, time) = Telemetry();
        for (var i = 0; i < SignInTelemetry.MaxSampledAddresses; i++)
            telemetry.RateLimited(From($"10.{i / 65536}.{i / 256 % 256}.{i % 256}"));
        Assert.Equal(SignInTelemetry.MaxSampledAddresses, telemetry.SampledAddresses);
        time.Advance(TimeSpan.FromMinutes(1));
        telemetry.RateLimited(From("198.51.100.1")); // one over the bound: the stale ones go
        Assert.Equal(1, telemetry.SampledAddresses);
        Assert.Equal(SignInTelemetry.MaxSampledAddresses + 1, Drain(queue).Count);
    }

    [Fact]
    public void A_flood_of_fresh_addresses_above_the_cap_neither_grows_the_map_nor_prunes_more_than_once_per_window()
    {
        // R668-1 / A-668-2 (#669): an IPv6 /48 alone is 65k /64 keys. Before the cap, every 429 past the bound ran an
        // O(n) prune that freed nothing.
        var (telemetry, queue, time) = Telemetry();
        for (var i = 0; i < SignInTelemetry.MaxSampledAddresses; i++)
            telemetry.RateLimited(From($"2001:db8:0:{i:x}::1"));
        Assert.Equal(SignInTelemetry.MaxSampledAddresses, telemetry.SampledAddresses);
        Assert.Equal(0, telemetry.Prunes);

        const int flood = 5_000;
        for (var i = 0; i < flood; i++)
            telemetry.RateLimited(From($"2001:db8:1:{i:x}::1"));
        Assert.Equal(SignInTelemetry.MaxSampledAddresses, telemetry.SampledAddresses); // capped
        Assert.Equal(1, telemetry.Prunes); // one prune for the whole window, not one per 429
        Assert.Equal(flood, telemetry.SkippedRateLimited);
        Assert.Equal(SignInTelemetry.MaxSampledAddresses, Drain(queue).Count); // the skipped ones were not sampled

        // Later in the same window, a new address is skipped without a second prune.
        time.Advance(TimeSpan.FromSeconds(30));
        telemetry.RateLimited(From("2001:db8:2::1"));
        Assert.Equal(1, telemetry.Prunes); // still the same window: no second prune
        Assert.Equal(flood + 1, telemetry.SkippedRateLimited);

        // The next window: one prune frees the stale entries and sampling resumes.
        time.Advance(TimeSpan.FromSeconds(30));
        telemetry.RateLimited(From("2001:db8:3::1"));
        Assert.Equal(2, telemetry.Prunes);
        Assert.Equal(1, telemetry.SampledAddresses);
        Assert.Single(Drain(queue));
    }

    [Fact]
    public void Skipped_rate_limited_sign_ins_are_logged_as_counts_once_per_thousand_not_once_per_request()
    {
        // R682-2 (#685): a flood that fills the sampling memory used to leave nothing in the logs.
        var logger = new ListLogger<SignInTelemetry>();
        var (telemetry, _, _) = Telemetry(logger: logger);
        for (var i = 0; i < SignInTelemetry.MaxSampledAddresses; i++)
            telemetry.RateLimited(From($"2001:db8:0:{i:x}::1"));
        Assert.Empty(logger.Lines); // full, but nothing skipped yet

        const int flood = 2 * SignInTelemetry.SkipLogEvery + 1; // skips 1, 1,001 and 2,001 log
        var addresses = new List<string>();
        for (var i = 0; i < flood; i++)
        {
            addresses.Add($"2001:db8:1:{i:x}::1");
            telemetry.RateLimited(From(addresses[^1]));
        }
        Assert.Equal(flood, telemetry.SkippedRateLimited);
        Assert.Equal(3, logger.Lines.Count); // not one per skipped request
        Assert.All(logger.Lines, l => Assert.Equal(LogLevel.Warning, l.Level));
        Assert.Equal(
            [
                $"Sign-in sampling memory is full ({SignInTelemetry.MaxSampledAddresses} addresses): 1 rate-limited sign-ins not sampled since start.",
                $"Sign-in sampling memory is full ({SignInTelemetry.MaxSampledAddresses} addresses): 1001 rate-limited sign-ins not sampled since start.",
                $"Sign-in sampling memory is full ({SignInTelemetry.MaxSampledAddresses} addresses): 2001 rate-limited sign-ins not sampled since start.",
            ],
            logger.Lines.Select(l => l.Text));

        // Counts only (ADR-0034): no address and no address key reaches the log.
        var keys = Keys();
        foreach (var line in logger.Lines.Select(l => l.Text))
        {
            Assert.DoesNotContain("2001:db8", line, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(keys.Address(ClientAddress.Key(IPAddress.Parse(addresses[0])))!.Value.ToString(), line, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Nothing_is_recorded_while_the_keys_are_off()
    {
        var (telemetry, queue, _) = Telemetry(new AnalyticsKeys(Config(), NullLogger<AnalyticsKeys>.Instance));
        Assert.False(telemetry.Enabled);
        telemetry.Record(From("203.0.113.9"), SignInOutcome.Success, Guid.NewGuid(), "");
        telemetry.RateLimited(From("203.0.113.9"));
        Assert.Empty(Drain(queue));
    }

    [Fact]
    public void An_unknown_identifier_is_stored_only_as_its_key_and_the_address_only_as_its_key()
    {
        var keys = Keys();
        var (telemetry, queue, _) = Telemetry(keys);
        telemetry.Record(From("2001:db8:1:2:3:4:5:6"), SignInOutcome.UnknownAccount, null, "SOMEONE@EXAMPLE.COM");
        var e = Assert.Single(Drain(queue));
        Assert.Equal(keys.Identifier("SOMEONE@EXAMPLE.COM"), e.SubjectKey);
        Assert.False(e.Known);
        Assert.Equal(keys.Address("2001:db8:1:2::/64"), e.AddressKey); // the limiter's key: an IPv6 client is its /64
        Assert.Null(e.Country);
        Assert.Equal("Other/Other", e.UaFamily);
    }

    // ---- GA relay validation and body (ADR-0034 §2) ----

    private static GaBatchRequest Batch(string json) => JsonSerializer.Deserialize<GaBatchRequest>(json)!;

    [Theory]
    [InlineData("""{"client_id":"123.456","events":[{"name":"page_view","params":{"page_location":"/deals/:id","session_id":1731400000,"engagement_time_msec":12}}]}""", true)]
    [InlineData("""{"client_id":"123.456","events":[{"name":"login"}]}""", true)]
    [InlineData("""{"events":[{"name":"page_view"}]}""", false)]
    [InlineData("""{"client_id":"has space","events":[{"name":"page_view"}]}""", false)]
    [InlineData("""{"client_id":"1","events":[]}""", false)]
    [InlineData("""{"client_id":"1"}""", false)]
    [InlineData("""{"client_id":"1","events":[null]}""", false)]
    [InlineData("""{"client_id":"1","events":[{"name":"page-view"}]}""", false)]
    [InlineData("""{"client_id":"1","events":[{"name":""}]}""", false)]
    [InlineData("""{"client_id":"1","events":[{"name":"x","params":{"k":1e400}}]}""", false)]
    [InlineData("""{"client_id":"1","events":[{"name":"x","params":{"bad-key":1}}]}""", false)]
    [InlineData("""{"client_id":"1","events":[{"name":"x","params":{"k":true}}]}""", false)]
    [InlineData("""{"client_id":"1","events":[{"name":"x","params":{"k":{"nested":1}}}]}""", false)]
    public void Only_names_and_short_values_pass(string json, bool valid) =>
        Assert.Equal(valid, GaRelay.Validate(Batch(json)) is null);

    [Fact]
    public void The_limits_are_25_events_25_params_and_100_characters()
    {
        string Events(int n) => string.Join(",", Enumerable.Repeat("""{"name":"e"}""", n));
        string Params(int n) => string.Join(",", Enumerable.Range(0, n).Select(i => $"\"p{i}\":1"));
        Assert.Null(GaRelay.Validate(Batch($$"""{"client_id":"1","events":[{{Events(25)}}]}""")));
        Assert.NotNull(GaRelay.Validate(Batch($$"""{"client_id":"1","events":[{{Events(26)}}]}""")));
        string WithParams(string p) => "{\"client_id\":\"1\",\"events\":[{\"name\":\"e\",\"params\":{" + p + "}}]}";
        Assert.Null(GaRelay.Validate(Batch(WithParams(Params(25)))));
        Assert.NotNull(GaRelay.Validate(Batch(WithParams(Params(26)))));
        Assert.Null(GaRelay.Validate(Batch(WithParams($"\"k\":\"{new string('a', 100)}\""))));
        Assert.NotNull(GaRelay.Validate(Batch(WithParams($"\"k\":\"{new string('a', 101)}\""))));
        Assert.NotNull(GaRelay.Validate(Batch($$"""{"client_id":"{{new string('1', 65)}}","events":[{"name":"e"}]}""")));
    }
}

/// <summary>An <see cref="ILogger{T}"/> that keeps every formatted line.</summary>
internal sealed class ListLogger<T> : ILogger<T>
{
    public List<(LogLevel Level, string Text)> Lines { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (Lines) Lines.Add((logLevel, formatter(state, exception) + (exception is null ? "" : " " + exception)));
    }
}

/// <summary>
/// A minimal MaxMind DB (format 2.0) with one IPv4 network mapped to <c>{ country: { iso_code } }</c>, DB-IP Lite's shape:
/// a 24-bit-record search tree along the prefix, the 16-byte separator, the data section and the metadata.
/// </summary>
internal static class TinyMmdb
{
    public static byte[] Country(byte[] network, int prefix, string iso) =>
        Build(network, prefix, Map(("country", Map(("iso_code", Str(iso))))));

    /// <summary>The network's record is a pointer into nowhere: a damaged file the reader rejects on lookup.</summary>
    public static byte[] Damaged(byte[] network, int prefix) => Build(network, prefix, [0x20, 0x7F, 0xFF]);

    private static byte[] Build(byte[] network, int prefix, byte[] data)
    {
        var nodes = prefix; // one node per prefix bit; the last points at the record
        var tree = new List<byte>();
        for (var i = 0; i < nodes; i++)
        {
            var bit = (network[i / 8] >> (7 - i % 8)) & 1;
            var next = i + 1 < nodes ? i + 1 : nodes + 16; // data offset 0 → node count + 16
            var (left, right) = bit == 0 ? (next, nodes) : (nodes, next); // nodes = "no data"
            Record(tree, left);
            Record(tree, right);
        }
        var meta = Map(
            ("node_count", UInt(6, (uint)nodes)),
            ("record_size", UInt(5, 24)),
            ("ip_version", UInt(5, 4)),
            ("database_type", Str("DBIP-Country-Lite")),
            ("languages", [0x01, 0x04, .. Str("en")]),
            ("binary_format_major_version", UInt(5, 2)),
            ("binary_format_minor_version", UInt(5, 0)),
            ("build_epoch", [0x08, 0x02, .. BitConverter.GetBytes(1_731_369_600UL).Reverse()]),
            ("description", Map(("en", Str("test")))));
        return [.. tree, .. new byte[16], .. data, 0xAB, 0xCD, 0xEF, .. "MaxMind.com"u8.ToArray(), .. meta];
    }

    private static void Record(List<byte> tree, int value) => tree.AddRange([(byte)(value >> 16), (byte)(value >> 8), (byte)value]);

    private static byte[] Str(string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        return [(byte)(0x40 | bytes.Length), .. bytes];
    }

    private static byte[] UInt(int type, uint value)
    {
        var bytes = BitConverter.GetBytes(value).Reverse().SkipWhile(b => b == 0).ToArray();
        return [(byte)((type << 5) | bytes.Length), .. bytes];
    }

    private static byte[] Map(params (string Key, byte[] Value)[] pairs) =>
        [(byte)(0xE0 | pairs.Length), .. pairs.SelectMany(p => Str(p.Key).Concat(p.Value))];
}
