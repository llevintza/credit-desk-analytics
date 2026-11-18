using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Context.Propagation;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Desk.Api.Telemetry;

/// <summary>
/// ADR-0037: traces, metrics and logs over OTLP, configured only by the standard <c>OTEL_EXPORTER_OTLP_*</c> variables.
/// With <see cref="EndpointKey"/> unset (local, CI, tests) nothing is registered: no provider, no exporter, no
/// listener. <see cref="DeskMetrics"/> is always registered; with no provider listening its counters cost one branch.
/// </summary>
public static class TelemetrySetup
{
    public const string EndpointKey = "OTEL_EXPORTER_OTLP_ENDPOINT";

    /// <summary>The OTel spec's name for the ratio of the parent-based ratio sampler (ADR-0037 §5).</summary>
    public const string SampleRatioKey = "OTEL_TRACES_SAMPLER_ARG";

    public const string ServiceName = "levisoft.creditdesk.api";
    public const string ServiceNamespace = "levisoft";

    /// <summary>
    /// The handler spans' source. ADR-0036's per-slice handler span (#694) starts its activities here; it is
    /// registered with the tracer now, so that wiring adds no telemetry configuration.
    /// </summary>
    public static readonly ActivitySource Handlers = new(DeskMetrics.MeterName);

    /// <summary>
    /// The standard meters exported besides <see cref="DeskMetrics"/>, chosen for the series budget (ADR-0037 §4).
    /// Routing and Kestrel are left out: they repeat the route and connection labels the server histogram has.
    /// </summary>
    internal static readonly string[] StandardMeters =
    [
        "Microsoft.AspNetCore.Hosting",
        "Microsoft.AspNetCore.Diagnostics",
        "Microsoft.AspNetCore.RateLimiting",
    ];

    /// <summary>
    /// <c>http.server.request.duration</c> buckets, seconds: 11 bounds (14 series per route and status, with sum and
    /// count) instead of the default 14 (17). The README §10 budgets fall between 0.1 s and 2.5 s.
    /// </summary>
    internal static readonly double[] ServerDurationBounds = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10];

    public static TelemetrySettings AddDeskTelemetry(this WebApplicationBuilder builder)
    {
        builder.Services.AddMetrics();
        builder.Services.TryAddSingleton<DeskMetrics>();
        var settings = TelemetrySettings.From(builder.Configuration, builder.Environment);
        builder.Services.AddSingleton(settings);
        if (!settings.Enabled)
            return settings;

        // Trace context only (A-705-2): the SDK's default also extracts and injects W3C baggage, which a caller controls.
        Sdk.SetDefaultTextMapPropagator(new TraceContextPropagator());

        builder.Services.AddOpenTelemetry()
            .ConfigureResource(r => r.AddAttributes(settings.ResourceAttributes()))
            .WithTracing(t => t
                .SetSampler(Sampler(settings.SampleRatio))
                .AddSource(Handlers.Name)
                .AddAspNetCoreInstrumentation(o => o.Filter = http => TraceScope.ShouldRecord(http.Request.Path, Activity.Current))
                .AddHttpClientInstrumentation()
                .AddNpgsql()
                .AddProcessor(new SpanScrubber()) // ahead of the exporter: it removes identifying attributes first
                .AddOtlpExporter())
            .WithMetrics(m => m
                .AddMeter(DeskMetrics.MeterName)
                .AddMeter(StandardMeters)
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation()
                .AddView("http.server.request.duration", new ExplicitBucketHistogramConfiguration { Boundaries = ServerDurationBounds })
                .AddOtlpExporter())
            .WithLogging(
                l => l.AddProcessor(new LogRedaction()).AddOtlpExporter(),
                o =>
                {
                    // The template and the (redacted) attributes go out, never the formatted text: that would carry
                    // the values LogRedaction removes.
                    o.IncludeFormattedMessage = false;
                    o.IncludeScopes = true;
                });
        return settings;
    }

    /// <summary>
    /// ADR-0037 §5 (A-705-1): what a caller sends never decides what is recorded. A remote parent's sampled flag
    /// (<c>traceparent … -01</c> or <c>-00</c>) goes through the same trace-id ratio as a root, so nobody can hide
    /// their requests from the traces or force them in past a lowered ratio; the inbound trace id is still kept, so a
    /// browser's trace (#697) joins the API's. Local parents (HttpClient and Npgsql under a server span) follow it.
    /// </summary>
    internal static Sampler Sampler(double ratio)
    {
        var root = new TraceIdRatioBasedSampler(ratio);
        return new ParentBasedSampler(root, remoteParentSampled: root, remoteParentNotSampled: root);
    }

    /// <summary>Logs, once at start, a sampler ratio that was set but could not be used.</summary>
    public static void LogTelemetrySettings(this WebApplication app)
    {
        var settings = app.Services.GetRequiredService<TelemetrySettings>();
        // The bad value itself is not logged: it may be anything pasted into the dashboard.
        if (settings.InvalidRatio)
            app.Logger.LogWarning("{Key} must be a number from 0 to 1; keeping {Ratio}.", SampleRatioKey, TelemetrySettings.DefaultRatio);
        app.Logger.LogInformation("OpenTelemetry export is {State}.", settings.Enabled ? "on" : "off");
    }
}

/// <summary>What <see cref="TelemetrySetup.AddDeskTelemetry"/> read from configuration, once, at start.</summary>
public sealed record TelemetrySettings(bool Enabled, double SampleRatio, string Version, string Environment, bool InvalidRatio)
{
    /// <summary>ADR-0037 §5: every root trace is kept; the arithmetic there shows the free tier holds it.</summary>
    public const double DefaultRatio = 1.0;

    public static TelemetrySettings From(IConfiguration config, IHostEnvironment env)
    {
        var raw = config[TelemetrySetup.SampleRatioKey];
        var ratio = DefaultRatio;
        var invalid = false;
        if (!string.IsNullOrWhiteSpace(raw))
        {
            if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && parsed is >= 0 and <= 1)
                ratio = parsed;
            else
                invalid = true;
        }
        return new TelemetrySettings(
            Enabled: !string.IsNullOrWhiteSpace(config[TelemetrySetup.EndpointKey]),
            SampleRatio: ratio,
            // The same value /health reports (HealthEndpoints).
            Version: config["APP_VERSION"] ?? "dev",
            Environment: env.EnvironmentName.ToLowerInvariant(),
            InvalidRatio: invalid);
    }

    /// <summary>
    /// <c>service.instance.id</c> is the deployed build (A-705-6, ADR-0037 §3): during a deploy's overlap the old and
    /// new instance push separate series instead of one series with two independent cumulative counters, and a cold
    /// start of the same build keeps its series (a random id per start would begin a new set each time the free
    /// instance wakes). One instance runs per build; a second one would need its own id.
    /// </summary>
    public IEnumerable<KeyValuePair<string, object>> ResourceAttributes() =>
    [
        new("service.name", TelemetrySetup.ServiceName),
        new("service.namespace", TelemetrySetup.ServiceNamespace),
        new("service.version", Version),
        new("service.instance.id", $"{TelemetrySetup.ServiceName}-{Version}"),
        new("deployment.environment", Environment),
        new("deployment.environment.name", Environment),
    ];
}

/// <summary>
/// Which server requests are traced (ADR-0037 §5): <c>/api</c> always (then the sampler decides), <c>/health/db</c>
/// at <see cref="HealthDbRatio"/>, nothing else. <c>/health</c> and <c>/api/health</c> are unthrottled probes, and static files and the SPA
/// fallback are anonymous and unlimited, so tracing them would let anyone spend the trace quota.
/// </summary>
public static class TraceScope
{
    public const double HealthDbRatio = 0.01;

    /// <summary>The SPA's liveness probe (#702, <see cref="HealthEndpoints.SpaProbePath"/>): never traced, with everything under it.</summary>
    public const string ApiHealth = HealthEndpoints.SpaProbePath;

    private static readonly Sampler HealthDb = new TraceIdRatioBasedSampler(HealthDbRatio);

    public static bool ShouldRecord(PathString path, Activity? activity)
    {
        if (path.StartsWithSegments("/health/db"))
            return activity is not null && KeepHealthDb(activity.TraceId);
        // /api/health (PR #702) is an unthrottled probe like /health, so it is never traced either (R705-1).
        if (path.StartsWithSegments(ApiHealth))
            return false;
        return path.StartsWithSegments("/api");
    }

    /// <summary>The same decision the ratio sampler makes, from the trace id, so it is stable for a trace.</summary>
    public static bool KeepHealthDb(ActivityTraceId traceId) =>
        HealthDb.ShouldSample(new SamplingParameters(default, traceId, "", ActivityKind.Server)).Decision == SamplingDecision.RecordAndSample;
}
