using AutoOrg.Core;
using AutoOrg.Runtime.Foundry;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace AutoOrg.Telemetry.Otlp;

/// <summary>
/// Zero-boilerplate OpenTelemetry OTLP exporter bootstrap subscribing to `OrgTelemetry.ActivitySourceName` ("AutoOrg.Runtime").
/// Reads `[telemetry]` (`otlp_endpoint`, `service_name`) from `bindings/aorg.&lt;env&gt;.toml`.
/// </summary>
public static class AutoOrgOtlpTelemetry
{
    public static TracerProvider? StartFromBindings(TelemetryBindingEntry? binding, string? fallbackServiceName = null)
    {
        if (binding is null || string.IsNullOrWhiteSpace(binding.OtlpEndpoint))
            return null;

        var serviceName = string.IsNullOrWhiteSpace(binding.ServiceName)
            ? (fallbackServiceName ?? "auto-org")
            : binding.ServiceName;

        var rawEndpoint = binding.OtlpEndpoint.Trim().TrimEnd('/');
        var useHttp = rawEndpoint.Contains(":4318", StringComparison.Ordinal)
                      || rawEndpoint.Contains(":14318", StringComparison.Ordinal)
                      || rawEndpoint.EndsWith("/v1/traces", StringComparison.OrdinalIgnoreCase);

        var endpointUri = useHttp && !rawEndpoint.EndsWith("/v1/traces", StringComparison.OrdinalIgnoreCase)
            ? new Uri(rawEndpoint + "/v1/traces")
            : new Uri(rawEndpoint);

        return Sdk.CreateTracerProviderBuilder()
            .SetResourceBuilder(ResourceBuilder.CreateDefault().AddService(serviceName))
            .AddSource(OrgTelemetry.ActivitySourceName)
            .AddOtlpExporter(opts =>
            {
                opts.Endpoint = endpointUri;
                opts.Protocol = useHttp ? OtlpExportProtocol.HttpProtobuf : OtlpExportProtocol.Grpc;
            })
            .Build();
    }
}
