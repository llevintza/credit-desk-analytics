using System.Diagnostics;

namespace Desk.Api.Telemetry;

/// <summary>
/// ADR-0037 §5 (A-705-2): calls to third parties (the GA Measurement Protocol, GitHub) carry no <c>traceparent</c>,
/// <c>tracestate</c> or <c>baggage</c> header. Our trace ids are ours, and a visitor's <c>baggage</c> header must not be
/// forwarded to anyone. The runtime's HTTP handler injects those headers whenever an activity is current, telemetry
/// on or off, so this is set on the client itself. The client span is still recorded.
/// </summary>
public static class ThirdPartyHttp
{
    public static IHttpClientBuilder WithoutTraceHeaders(this IHttpClientBuilder builder) =>
        builder.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            ActivityHeadersPropagator = DistributedContextPropagator.CreateNoOutputPropagator(),
        });
}
