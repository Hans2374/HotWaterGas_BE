using Services.DTOs;
using Services.Interfaces;

namespace Services.Interfaces;

/// <summary>
/// The readiness verdict for the backend.
/// </summary>
/// <remarks>
/// <para>
/// <b>The verdict is separate from the probe.</b> The probe asks the
/// database a question; this service decides what the readiness endpoint
/// should say about the answer. Keeping the two apart is what lets the
/// readiness behaviour be tested offline, without a live PostgreSQL
/// instance.
/// </para>
/// </remarks>
public interface IDatabaseReadinessService
{
    /// <summary>
    /// Produces the readiness verdict.
    /// </summary>
    /// <param name="cancellationToken">A token that cancels the check.</param>
    /// <returns>
    /// The verdict: whether the database is reachable, and the sanitized
    /// detail of the failure when it is not.
    /// </returns>
    Task<DatabaseConnectivityResult> CheckReadinessAsync(
        CancellationToken cancellationToken = default);
}
