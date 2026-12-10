namespace Services.DTOs;

/// <summary>
/// The result of a readiness connectivity check.
/// </summary>
/// <remarks>
/// <para>
/// <b>The outcome is a value, not an exception.</b> A readiness probe has
/// three distinguishable outcomes — reachable, unreachable, and timed out —
/// and they imply different remedies: the service can serve traffic, the
/// database connection must be fixed, or the database is responding too
/// slowly. The third is separated from the second because a timeout is
/// usually a capacity or latency problem rather than a connectivity one.
/// </para>
/// <para>
/// <b>No secret is carried here.</b> The result never contains a
/// connection string, a hostname, a port, a username or a password. The
/// failure detail is the exception's <i>type</i> only.
/// </para>
/// </remarks>
public enum DatabaseConnectivityStatus
{
    /// <summary>
    /// The database responded to the connectivity check.
    /// </summary>
    Reachable = 0,

    /// <summary>
    /// The database could not be reached.
    /// </summary>
    /// <remarks>
    /// The check failed with an exception that was not a timeout — for
    /// example a refused connection, a DNS failure or an authentication
    /// failure.
    /// </remarks>
    Unreachable = 1,

    /// <summary>
    /// The check exceeded its bounded timeout.
    /// </summary>
    /// <remarks>
    /// The database may well be reachable, but it did not answer within
    /// the budget. This is deliberately distinct from
    /// <see cref="Unreachable"/>.
    /// </remarks>
    TimedOut = 2,
}

/// <summary>
/// The result of the readiness connectivity check.
/// </summary>
/// <remarks>
/// <para>
/// <b>The status is the contract.</b> A caller decides what to do from
/// <see cref="Status"/> alone: <see cref="DatabaseConnectivityStatus.Reachable"/>
/// means the endpoint may report success, and the other two mean it must
/// report a non-success status.
/// </para>
/// </remarks>
public sealed class DatabaseConnectivityResult
{
    /// <summary>
    /// Construct a result.
    /// </summary>
    /// <param name="status">The status of the check.</param>
    /// <param name="elapsedMilliseconds">
    /// How long the check took, in milliseconds.
    /// </param>
    /// <param name="failureDetail">
    /// A short, secret-free description of the failure, or <c>null</c>
    /// when the database was reached.
    /// </param>
    public DatabaseConnectivityResult(
        DatabaseConnectivityStatus status,
        long elapsedMilliseconds,
        string? failureDetail = null)
    {
        Status = status;
        ElapsedMilliseconds = elapsedMilliseconds;
        FailureDetail = failureDetail;
    }

    /// <summary>The status of the check.</summary>
    public DatabaseConnectivityStatus Status { get; }

    /// <summary>
    /// How long the check took, in milliseconds.
    /// </summary>
    /// <remarks>
    /// The elapsed time is reported so the diagnostic can show that the
    /// check was bounded, and so an operator can see how close a slow
    /// database is to the timeout. It carries no information about the
    /// database's identity.
    /// </remarks>
    public long ElapsedMilliseconds { get; }

    /// <summary>
    /// A short, secret-free description of the failure, or <c>null</c> when
    /// the database was reached.
    /// </summary>
    /// <remarks>
    /// The detail is the exception's <i>type</i> only. It never contains a
    /// connection string, a hostname, a port, a username or a password.
    /// </remarks>
    public string? FailureDetail { get; }

    /// <summary>
    /// Whether the database answered the connectivity check.
    /// </summary>
    public bool IsReachable => Status == DatabaseConnectivityStatus.Reachable;
}
