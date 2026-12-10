using Services.DTOs;

namespace Services.Interfaces;

/// <summary>
/// Performs a read-only connectivity check against the application's
/// database.
/// </summary>
/// <remarks>
/// <para>
/// <b>The probe is the seam between the readiness decision and the
/// database.</b> The readiness endpoint's decision — reachable, unreachable
/// or timed out — is a pure function of what this probe reports, so
/// keeping the database access behind this interface is what lets the
/// decision be tested offline, without a live PostgreSQL instance.
/// </para>
/// <para>
/// <b>The probe is read-only.</b> An implementation must not create, alter
/// or delete a database object, must not write a row, and must not run a
/// migration. A connectivity check opens a connection and reads.
/// </para>
/// <para>
/// <b>The probe is bounded.</b> An implementation must apply a timeout so
/// the health endpoint can never hang indefinitely waiting on a
/// half-open connection.
/// </para>
/// </remarks>
public interface IDatabaseConnectivityProbe
{
    /// <summary>
    /// Performs the read-only connectivity check.
    /// </summary>
    /// <param name="cancellationToken">
    /// A token that cancels the check. The probe must also apply its own
    /// bounded timeout, so the check terminates even when the caller
    /// supplies no token.
    /// </param>
    /// <returns>
    /// The outcome of the check: reachable, unreachable, or timed out.
    /// </returns>
    Task<DatabaseConnectivityResult> CheckAsync(
        CancellationToken cancellationToken = default);
}
