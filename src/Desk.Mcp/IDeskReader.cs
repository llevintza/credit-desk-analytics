using System.Text.Json;

namespace Desk.Mcp;

/// <summary>
/// Where the tools read from: the desk API over HTTPS (<see cref="DeskApiClient"/>, API mode) or the API's own handlers
/// in-process over a local database (<see cref="LocalDb.LocalDesk"/>, local-DB mode, #558). Both answer the same
/// <c>/api</c> paths with the same JSON, and both raise an <see cref="ModelContextProtocol.McpException"/> on failure.
/// </summary>
internal interface IDeskReader
{
    /// <summary>GETs <paramref name="path"/> and returns the JSON body.</summary>
    Task<JsonElement> GetJsonAsync(string path, CancellationToken ct);

    /// <summary>POSTs <paramref name="body"/> as JSON to <paramref name="path"/> and returns the JSON body.</summary>
    Task<JsonElement> PostJsonAsync(string path, object body, CancellationToken ct);
}
