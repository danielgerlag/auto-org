using AutoOrg.Visualizer;

namespace AutoOrg.Server;

/// <summary>What the org did: single events, whole correlations, and totals per node.</summary>
internal static class TelemetryHttp
{
    public static void MapEndpoints(OrgRoutes routes)
    {
        routes.MapRead("/flights", (ctx, org) => MissionHost.QueryFlights(ctx, org.Engine));
        routes.MapRead("/correlations", (ctx, org) => MissionHost.QueryCorrelations(ctx, org.Engine));
        routes.MapRead("/telemetry", (_, org) => Results.Json(org.Engine.GetTelemetrySnapshot()));
    }
}
