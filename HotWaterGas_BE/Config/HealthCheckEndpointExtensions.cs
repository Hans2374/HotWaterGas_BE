using Microsoft.AspNetCore.Http;
using Services.Interfaces;

namespace HotWaterGas_BE.Config;

/// <summary>
/// The liveness and readiness health endpoints.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why there are two endpoints.</b> They answer two different questions,
/// and conflating them is a well-known way to cause outages:
/// </para>
/// <list type="bullet">
/// <item><description>
/// <b>Liveness</b> (<c>GET /health</c>): is the process running and able
/// to respond to HTTP? A failure means <i>restart this container</i>.
/// </description></item>
/// <item><description>
/// <b>Readiness</b> (<c>GET /health/ready</c>): can the instance do the
/// work it is asked to do? A failure means <i>stop sending traffic here</i>
/// — but do <b>not</b> restart the container.
/// </description></item>
/// </list>
/// <para>
/// <b>Why liveness must not consult the database.</b> If liveness depended
/// on the database, a database outage would make every backend container
/// look dead. The orchestrator would then restart all of them — which
/// would not fix the database, would discard in-flight work, and would
/// turn a dependency outage into a self-inflicted outage. So liveness is
/// deliberately dependency-free, and it stays responsive while the
/// database is unavailable.
/// </para>
/// <para>
/// <b>Why readiness does consult the database.</b> Every meaningful request
/// path in this application reads or writes the database, so an instance
/// that cannot reach it cannot serve. Reporting it as not-ready takes the
/// instance out of rotation without killing it.
/// </para>
/// <para>
/// <b>The responses are sanitized by construction.</b> The readiness
/// response carries the <i>status</i> of the check and its elapsed time.
/// It never carries a connection string, a host, a port, a username, a
/// password, a SQL fragment or an exception message. The underlying
/// exception is logged — the logger is the framework's own rendering of it
/// — and never returned to the caller.
/// </para>
/// </remarks>
public static class HealthCheckEndpointExtensions
{
    /// <summary>
    /// The liveness route.
    /// </summary>
    /// <remarks>
    /// The route is a constant, so the endpoint and any deployment
    /// configuration that references it cannot drift apart.
    /// </remarks>
    public const string LivenessRoute = "/health";

    /// <summary>
    /// The readiness route.
    /// </summary>
    public const string ReadinessRoute = "/health/ready";

    /// <summary>
    /// The application version reported by the liveness endpoint.
    /// </summary>
    public const string ApplicationVersion = "1.0.0";

    /// <summary>
    /// Maps the liveness and readiness endpoints.
    /// </summary>
    /// <param name="endpoints">The endpoint route builder.</param>
    /// <returns>The route builder, for chaining.</returns>
    /// <remarks>
    /// The endpoints are anonymous: a health probe carries no credential,
    /// and requiring one would make the probe unauthenticated-but-failing.
    /// They are mapped after the authentication and authorization
    /// middleware, exactly as the other routes are, so the pipeline
    /// behaviour is identical.
    /// </remarks>
    public static IEndpointRouteBuilder MapHealthCheckEndpoints(
        this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        // ── Liveness ──────────────────────────────────────────────────────
        //
        // The process is alive and able to answer an HTTP request. That
        // is the WHOLE claim. It deliberately consults no dependency, so
        // it answers 200 even while the database is unavailable.
        endpoints.MapGet(LivenessRoute, () => Results.Ok(new
        {
            status = "healthy",
            timestamp = DateTime.UtcNow,
            version = ApplicationVersion,
        }));

        // ── Readiness ─────────────────────────────────────────────────────
        //
        // The instance can reach the database it needs. The check is
        // read-only and bounded by the configured timeout, so this
        // endpoint can never hang indefinitely.
        endpoints.MapGet(ReadinessRoute, async (
            IDatabaseReadinessService readiness,
            CancellationToken cancellationToken) =>
        {
            var result = await readiness.CheckReadinessAsync(cancellationToken);

            if (result.IsReachable)
            {
                return Results.Ok(new
                {
                    status = "ready",
                    database = "reachable",
                    elapsedMs = result.ElapsedMilliseconds,
                });
            }

            // 503 Service Unavailable is the standard readiness verdict:
            // the instance is running but must not receive traffic. The
            // reason is a fixed, sanitized token — never an exception
            // message and never a connection detail.
            return Results.Json(
                new
                {
                    status = "not_ready",
                    database = result.Status == Services.DTOs.DatabaseConnectivityStatus.TimedOut
                        ? "timeout"
                        : "unreachable",
                    elapsedMs = result.ElapsedMilliseconds,
                },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        });

        return endpoints;
    }
}
