using System.Text.Json;
using System.Text.Json.Serialization;
using Desk.Api.AccessRequests;
using Desk.Api.Auth;
using Desk.Api.Marks;
using Desk.Api.Positions;
using Desk.Data.App;
using Desk.Data.Deals;
using Desk.Data.Funds;
using Desk.Data.Insights;
using Desk.Data.Grid;
using Desk.Data.Marks;

namespace Desk.Api;

/// <summary>
/// System.Text.Json source generation for the API's DTOs (README §8): no reflection on the hot path, trimming-safe.
/// The positions block itself is written by <see cref="ColumnarSerializer"/> straight from its column buffers.
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(GridRequest))]
[JsonSerializable(typeof(LoginRequest))]
[JsonSerializable(typeof(RefreshRequest))]
[JsonSerializable(typeof(Microsoft.AspNetCore.Authentication.BearerToken.AccessTokenResponse))]
[JsonSerializable(typeof(MeResponse))]
[JsonSerializable(typeof(HealthResponse))]
[JsonSerializable(typeof(Desk.Api.Analytics.GaBatchRequest))]
[JsonSerializable(typeof(DbHealthResponse))]
[JsonSerializable(typeof(AsOfResponse))]
[JsonSerializable(typeof(CatalogColumn[]))]
[JsonSerializable(typeof(PortfolioResponse[]))]
[JsonSerializable(typeof(PresetResponse[]))]
[JsonSerializable(typeof(SavePresetRequest))]
[JsonSerializable(typeof(BuiltInState))]
[JsonSerializable(typeof(FundPerformance))]
[JsonSerializable(typeof(InsightsResult))]
[JsonSerializable(typeof(DealList))]
[JsonSerializable(typeof(DealDetail))]
[JsonSerializable(typeof(Desk.Data.History.PositionHistory))]
[JsonSerializable(typeof(MarkHello))]
[JsonSerializable(typeof(Mark))]
[JsonSerializable(typeof(MarkBye))]
[JsonSerializable(typeof(MarkTotalsResponse))]
[JsonSerializable(typeof(UsageReport))]
[JsonSerializable(typeof(AccessRequestBody))]
[JsonSerializable(typeof(AccessRequestReceived))]
[JsonSerializable(typeof(AccessRequestView))]
[JsonSerializable(typeof(AccessRequestView[]))]
[JsonSerializable(typeof(AccessRequestApproval))]
[JsonSerializable(typeof(AccessRequestSummary))]
[JsonSerializable(typeof(Desk.Api.Admin.AccessMonitorReport))]
[JsonSerializable(typeof(Desk.Api.Admin.AccessMonitorSummary))]
[JsonSerializable(typeof(Desk.Api.Admin.AccountKeyMap))]
[JsonSerializable(typeof(Desk.Api.Admin.KeyLookupRequest))]
[JsonSerializable(typeof(Desk.Api.Admin.KeyLookupResult))]
// P3 grid cells are object: the runtime types they can hold must be known to the generator.
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(int))]
public sealed partial class DeskJsonContext : JsonSerializerContext;
