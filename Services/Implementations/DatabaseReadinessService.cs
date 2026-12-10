using Services.DTOs;
using Services.Interfaces;

namespace Services.Implementations;

/// <summary>
/// The readiness verdict for the backend.
/// </summary>
/// <remarks>
/// <para>
/// <b>What readiness means here.</b> Readiness answers one question: can
/// the backend do the work it is asked to do? For this application that
/// means the database — every meaningful request path reads or writes it.
/// So readiness is a database connectivity check, and a failure to reach
/// the database means the instance must not receive traffic.
/// </para>
/// <para>
/// <b>What liveness means, by contrast.</b> Liveness answers a different
/// question: is the process still running and able to respond to HTTP? It
/// must NOT consult the database, because a database outage is not a
/// reason to restart the backend — restarting it would not fix the
/// database, and it would discard in-flight work. The liveness endpoint
/// therefore never touches the probe, and it stays responsive while the
/// database is unavailable.
/// </para>
/// <para>
/// <b>The diagnostic is sanitized by construction.</b> The verdict carries
/// the exception <i>type</i> only, never a connection string, a host, a
/// port, a username, a password or a SQL fragment. The endpoint renders
/// exactly what this service returns, and nothing more.
/// </para>
/// </remarks>
public sealed class DatabaseReadinessService : IDatabaseReadinessService
{
    private readonly IDatabaseConnectivityProbe _probe;

    /// <summary>
    /// Construct the service.
    /// </summary>
    /// <param name="probe">The read-only connectivity probe.</param>
    public DatabaseReadinessService(IDatabaseConnectivityProbe probe)
    {
        _probe = probe;
    }

    /// <inheritdoc />
    public Task<DatabaseConnectivityResult> CheckReadinessAsync(
        CancellationToken cancellationToken = default)
    {
        return _probe.CheckAsync(cancellationToken);
    }
}
