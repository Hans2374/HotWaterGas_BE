using Microsoft.Extensions.Logging;

namespace HotWaterGas_BE.Config;

/// <summary>
/// The logging guard that keeps the hub's query token out of the logs.
/// </summary>
/// <remarks>
/// <para>
/// <b>The leak is real, and it is in the framework.</b> ASP.NET Core's
/// <c>Microsoft.AspNetCore.Hosting.Diagnostics</c> logger writes a
/// <c>Request starting</c> line at <see cref="LogLevel.Information"/>
/// that carries the <b>full URL</b>, query string included. On the hub's
/// WebSocket URL that query string contains the access token, so an
/// unguarded host writes the Admin's bearer token to disk on every
/// connection.
/// </para>
/// <para>
/// <b>Application code cannot fix it.</b> The <c>Request starting</c> line
/// is written before the request pipeline runs, so no middleware — not
/// even one that rewrites <c>Request.QueryString</c> — can prevent it.
/// The only lever is the category's own log level.
/// </para>
/// <para>
/// <b>The guard is applied at the category level.</b> The whole
/// <c>Microsoft.AspNetCore.Hosting.Diagnostics</c> category is raised to
/// <see cref="LogLevel.Warning"/>, which removes the two URL-bearing
/// <see cref="LogLevel.Information"/> lines ("Request starting" and
/// "Request finished") and keeps everything the category still emits at
/// warning level or above. The trade-off is deliberate and is recorded in
/// the S5 implementation report: the host no longer logs one request line
/// per request, and it no longer risks logging a bearer token.
/// </para>
/// </remarks>
public static class RequestUrlLoggingGuard
{
    /// <summary>
    /// The category that writes the request's URL.
    /// </summary>
    public const string HostingDiagnosticsCategory = "Microsoft.AspNetCore.Hosting.Diagnostics";

    /// <summary>
    /// Prevents the request URL — and therefore the hub's access token —
    /// from reaching the logs.
    /// </summary>
    /// <param name="logging">The logging builder.</param>
    /// <remarks>
    /// This must be called on the application's own logging builder, before
    /// the host is built, and on the offline test host's builder too — the
    /// test host runs the same pipeline as the deployed application, and a
    /// confidentiality regression must be observable there.
    /// </remarks>
    public static void SuppressRequestUrlLogging(ILoggingBuilder logging)
    {
        ArgumentNullException.ThrowIfNull(logging);

        logging.AddFilter(HostingDiagnosticsCategory, LogLevel.Warning);
    }
}
