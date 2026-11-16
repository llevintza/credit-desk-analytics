using System.IO.Compression;
using Desk.Api;
using Desk.Api.AccessRequests;
using Desk.Api.Analytics;
using Desk.Api.Admin;
using Desk.Api.Audit;
using Desk.Api.Auth;
using Desk.Api.Deals;
using Desk.Data.Deals;
using Desk.Api.Funds;
using Desk.Data.Funds;
using Desk.Api.Hardening;
using Desk.Api.Insights;
using Desk.Api.Lab;
using Desk.Data.Insights;
using Desk.Api.Limits;
using Desk.Api.Marks;
using Desk.Data.Marks;
using Desk.Api.Positions;
using Desk.Api.RepoAccess;
using Desk.Api.Retention;
using Desk.Api.Telemetry;
using Desk.Data.Grid;
using Desk.Data;
using Desk.Data.App;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

// Structured logs outside Development: one JSON object per line, with the request id scope (README §7.3).
if (!builder.Environment.IsDevelopment())
{
    builder.Logging.ClearProviders();
    builder.Logging.AddJsonConsole(o => o.IncludeScopes = true);
}
// ADR-0037: OTLP traces, metrics and logs, only when OTEL_EXPORTER_OTLP_ENDPOINT is set; the console sink above stays.
builder.AddDeskTelemetry();

builder.Services.AddDeskData(builder.Configuration);
builder.Services.AddDeskAuth();
builder.Services.AddDeskCors(builder.Configuration, builder.Environment);
builder.Services.AddSingleton<DemoAccounts>();
// A year, not the 30-day default (#66); UseHsts below sends it outside Development, over https only.
builder.Services.AddHsts(o => o.MaxAge = SecurityHeaders.HstsMaxAge);
// Forwarded headers (host-wide): behind Render, X-Forwarded-Proto only; ClientAddress resolves the client IP (ADR-0005).
builder.Services.AddSingleton<IPostConfigureOptions<ForwardedHeadersOptions>, ClientAddress.ProtoOnly>();
builder.Services.AddDeskRateLimiting(LimitsOptions.From(builder.Configuration), ClientAddress.From(builder.Configuration), MarksOptions.From(builder.Configuration));
builder.Services.AddSingleton<AuditQueue>();
builder.Services.AddRetentionSlot<AuditRetention>();
// ADR-0029: ACCESS_REQUESTS_ENABLED (default off) and the pending cap, read once here.
builder.Services.AddSingleton<AccessRequestOptions>();
builder.Services.AddSingleton<DemoAccountOptions>();
builder.Services.AddRetentionSlot<AccessRequestRetention>();
// ADR-0034 (#648): the pseudonymous key, sign-in telemetry and the GA relay. Every id and secret is a Render env var;
// with none set, all of it is inert. The sign-in events join the shared idle purge as one more slot (R652-3).
builder.Services.AddSingleton<AnalyticsKeys>();
builder.Services.AddSingleton<AnalyticsOptions>();
builder.Services.AddSingleton<CountryLookup>();
builder.Services.AddSingleton<SignInTelemetry>();
builder.Services.AddRetentionSlot<SignInEventRetention>();
// ADR-0034 §6 (#649): the breach heuristics, run by the audit writer on write; alerts share the slot above.
builder.Services.AddSingleton<AccessAlertOptions>();
builder.Services.AddSingleton<AccessAlertEvaluator>();
builder.Services.AddSingleton<GaForwarder>();
// The handler's own logging would write the request URI, and the URI carries the GA API secret.
// No trace headers to Google either (ADR-0037 §5).
builder.Services.AddHttpClient(GaRelay.HttpClientName).RemoveAllLoggers().WithoutTraceHeaders();
builder.Services.AddSingleton<DbHealthProbe>();
builder.Services.AddHostedService<AuditWriter>();
builder.Services.AddRetentionPurgeTimer(); // the one idle purge timer: every slot above, at most one DB wake a day (#639, #654)
// The read side the MCP server's local-DB mode shares (ADR-0031 §3, #558): see DeskReadServices below.
builder.Services.AddDeskReadServices(builder.Configuration);
// ADR-0035: GitHub-verified repo access check. Off by default; half-configured Enabled=true fails start-up.
builder.AddGitHubAccess();
builder.Services.AddSingleton<MarkRepository>();
builder.Services.AddSingleton<MarkUniverses>();
builder.Services.AddSingleton<UsageRepository>();
// README §7.2 (#211): warns at start when the permits and the insights fan-out don't fit DB_MAX_POOL_SIZE.
builder.Services.AddHostedService<ConnectionBudgetCheck>();
builder.Services.AddSingleton(InsightsFaults.From(builder.Configuration, builder.Environment));
// ADR-0021: ENTITLEMENTS_MODE=all (default) | grants. An unknown value throws here, so the app never starts with it.
builder.Services.AddSingleton(EntitlementsMode.Create(builder.Configuration));
builder.Services.AddProblemDetails();
// OpenAPI document (README §8) at /openapi/v1.json, browsable at /swagger (admin only).
builder.Services.AddOpenApi(o => o.AddOperationTransformer<PipelineResponses>().AddDocumentTransformer((doc, _, _) =>
{
    doc.Info.Title = "Credit Desk Analytics API";
    doc.Info.Description = "Front-office analytics API for a structured-credit desk. Everything under /api except login and refresh needs a bearer access token.";
    // Behind a TLS-terminating proxy the generated server is http://; Swagger UI then
    // "Try it out"s over HTTP. Empty servers make the UI use the page's origin (relative).
    doc.Servers = [];
    return Task.CompletedTask;
}));
builder.Services.AddResponseCompression(o =>
{
    o.EnableForHttps = true;
    o.Providers.Add<BrotliCompressionProvider>();
    o.Providers.Add<GzipCompressionProvider>();
    // Every grid format, not only the default list's application/json (ADR-0028: MessagePack went uncompressed).
    o.MimeTypes = [.. ResponseCompressionDefaults.MimeTypes, ColumnarSerializer.MsgPackContentType, ColumnarSerializer.RowJsonContentType];
});
builder.Services.Configure<BrotliCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);
builder.Services.Configure<GzipCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);

var app = builder.Build();

// Checked at start (ADR-0034 §1): a key secret that is set but too short stops start-up, naming only the variable;
// an unset one logs its warning once, here. The other analytics settings warn here too.
app.Services.GetRequiredService<AnalyticsKeys>();
app.Services.GetRequiredService<AnalyticsOptions>();
app.Services.GetRequiredService<AccessAlertOptions>();
app.LogTelemetrySettings();

// Order matters: CORS answers preflights before anything else can refuse them; maintenance answers before anything
// that can reach the database; rate limiting partitions by the authenticated user; the audit middleware sees only
// admitted requests; authorization runs last.
app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseMiddleware<SecurityHeaders>();
if (!app.Environment.IsDevelopment())
    app.UseHsts();
app.UseDeskCors();
app.UseMiddleware<MaintenanceMode>();
// The Performance Lab's forced encoding (dev knobs only; ADR-0028) must rewrite Accept-Encoding before compression.
app.UseLabEncoding();
app.UseResponseCompression();
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseRouting();
// Only paths that need a session read the bearer token: /health and the SPA never load the key ring, so they can't
// wake the database (maintenance mode, platform probes). SessionLimits drops a token past the account's expiry,
// the 24 h limit or a logout, before the rate limiter keys on the user.
app.UseWhen(MaintenanceMode.IsSessionPath, b => b.UseAuthentication().UseMiddleware<SessionLimits>());
// UseAuthentication on a branch doesn't mark the app, and WebApplication would then add a global one at the very
// start of the pipeline (before maintenance mode). Mark it so the path-scoped one above is the only one.
((IApplicationBuilder)app).Properties["__AuthenticationMiddlewareSet"] = true;
// Before the limiter: a failed login's wait for its response-time floor holds no /api concurrency permit (#230).
app.UseMiddleware<LoginFloor>();
app.UseRateLimiter();
// After the limiter: rejected (429) requests are not written to the audit table.
app.UseMiddleware<AuditMiddleware>();
app.UseAuthorization();
app.UseDeskSwagger();

// No antiforgery: a bearer token in Authorization is never sent by the browser on its own, so there is no CSRF to
// defend against (ADR-0024).
var api = app.MapGroup("/api")
    .RequireAuthorization();
app.MapHealthEndpoints();
app.MapGitHubAccess();
api.MapAuthEndpoints();
api.MapGaRelayEndpoints();
api.MapMetaEndpoints();
api.MapPositionsEndpoints();
api.MapPositionHistoryEndpoints();
api.MapFundEndpoints();
api.MapInsightsEndpoints();
api.MapDealEndpoints();
api.MapMarksEndpoints();
api.MapAdminEndpoints();
api.MapAccessMonitorEndpoints();
api.MapAccessRequestEndpoints(app.Services.GetRequiredService<AccessRequestOptions>());
api.MapAccessRequestAdminEndpoints(app.Services.GetRequiredService<AccessRequestOptions>());
api.MapFallback(() => Results.NotFound()).ExcludeFromDescription();

// Client-side routes fall back to the SPA; /api/* never does. /swagger and /openapi are
// 404 endpoints when Swagger is off, so they never reach this fallback either.
app.MapFallbackToFile("index.html").ExcludeFromDescription();

app.Run();

public partial class Program;

/// <summary>
/// The read-side services behind the meta, positions, funds, insights and deals endpoints: repositories, the meta
/// snapshot, the response caches and the JSON context. Desk.Api registers them here, and the MCP server's local-DB mode
/// (ADR-0031 §3, #558) registers the same list for its in-process host, so the two can't drift. Declared in this file
/// (DI registration only, the EntitlementArchitectureTests allowlist) so the allowlist does not grow. Entitlements,
/// limits and fault injection stay with each host.
/// </summary>
public static class DeskReadServices
{
    public static IServiceCollection AddDeskReadServices(this IServiceCollection services, IConfiguration config)
    {
        services.AddSingleton<GridRepository>();
        services.AddSingleton<FundRepository>();
        services.AddSingleton<DealRepository>();
        services.AddSingleton<Desk.Data.History.PositionHistoryRepository>();
        services.AddSingleton(InsightsOptions.From(config));
        services.AddSingleton<InsightsRepository>();
        services.AddSingleton<MetaRepository>();
        services.AddSingleton<PresetRepository>();
        services.AddSingleton<MetaCache>();
        services.AddSingleton<PositionsCache>();
        services.AddSingleton<PresetListCache>();
        services.ConfigureHttpJsonOptions(o => o.SerializerOptions.TypeInfoResolverChain.Insert(0, DeskJsonContext.Default));
        // The positions handlers count grid queries (ADR-0037); with no telemetry provider listening that's a no-op.
        services.AddMetrics();
        services.TryAddSingleton<DeskMetrics>();
        return services;
    }
}
