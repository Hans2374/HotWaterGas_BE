namespace Services.DTOs;

/// <summary>
/// The outcome of the startup schema check for the AI generation job table.
/// </summary>
/// <remarks>
/// <para>
/// <b>The check is read-only.</b> The check asks PostgreSQL's own catalog
/// whether the table resolves under the application's effective
/// <c>search_path</c>. It never creates, alters, repairs, deletes or
/// writes anything, and it never runs a migration.
/// </para>
/// <para>
/// <b>Why the outcome is a value, not an exception.</b> The check has three
/// distinguishable outcomes — present, missing, unreachable — and the
/// three of them must not collapse into one. A connection failure must
/// never be reported as a missing table, because the remedy is completely
/// different: a missing table needs a migration, an unreachable database
/// needs a network or credential fix. The result type therefore carries
/// the distinction explicitly, and the caller turns the result into either
/// a silent pass, a loud failure, or a distinct failure.
/// </para>
/// <para>
/// <b>No secret is carried here.</b> The result never contains a
/// connection string, a hostname, a port, a username or a password. The
/// failure detail is limited to the exception type and the exception's own
/// message, which PostgreSQL's client raises for a connectivity problem.
/// </para>
/// </remarks>
public enum AiGenerationJobSchemaStatus
{
    /// <summary>
    /// The table exists and resolves under the application's effective
    /// <c>search_path</c>.
    /// </summary>
    Present = 0,

    /// <summary>
    /// The table does not resolve under the application's effective
    /// <c>search_path</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This status means exactly one thing: the identifier
    /// <c>"AiGenerationJobs"</c> did not resolve to a relation through the
    /// session's <c>search_path</c>. It does NOT mean "the table is
    /// absent from the database" — a table that exists in a schema which
    /// is not on the <c>search_path</c> produces this status too, and so
    /// does a table that exists under a different name or casing.
    /// </para>
    /// </remarks>
    Missing = 1,

    /// <summary>
    /// The check could not be completed because the database could not be
    /// reached, or because the catalog query failed for some other reason.
    /// </summary>
    /// <remarks>
    /// This status is deliberately distinct from
    /// <see cref="Missing"/>. It must never be reported as a missing
    /// table.
    /// </remarks>
    Unreachable = 2,
}

/// <summary>
/// The result of the startup schema check for the AI generation job table.
/// </summary>
/// <remarks>
/// <para>
/// <b>The status is the contract.</b> A caller decides what to do from
/// <see cref="Status"/> alone. The status is one of three values, and each
/// one implies a different remedy:
/// <see cref="AiGenerationJobSchemaStatus.Present"/> means startup
/// continues, <see cref="AiGenerationJobSchemaStatus.Missing"/> means a
/// migration is required, and
/// <see cref="AiGenerationJobSchemaStatus.Unreachable"/> means the
/// database connection itself must be fixed.
/// </para>
/// </remarks>
public sealed class AiGenerationJobSchemaResult
{
    /// <summary>
    /// Construct a result.
    /// </summary>
    /// <param name="status">The status of the check.</param>
    /// <param name="resolvedName">
    /// The fully qualified name PostgreSQL resolved for the table, or
    /// <c>null</c> when the table did not resolve.
    /// </param>
    /// <param name="failureDetail">
    /// A short, secret-free description of why the check could not be
    /// completed, or <c>null</c> when the check completed.
    /// </param>
    public AiGenerationJobSchemaResult(
        AiGenerationJobSchemaStatus status,
        string? resolvedName = null,
        string? failureDetail = null)
    {
        Status = status;
        ResolvedName = resolvedName;
        FailureDetail = failureDetail;
    }

    /// <summary>The status of the check.</summary>
    public AiGenerationJobSchemaStatus Status { get; }

    /// <summary>
    /// The fully qualified name PostgreSQL resolved for the table, or
    /// <c>null</c> when the table did not resolve.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The value is the catalog's own fully qualified name, for example
    /// <c>public."AiGenerationJobs"</c>. It names the schema the table
    /// was actually resolved in, which is what makes the check meaningful:
    /// it proves the table was found <i>through</i> the
    /// <c>search_path</c>, and it makes the diagnostic actionable, because
    /// it tells the operator which schema the table was found in — or
    /// implies the operator must put the right schema on the
    /// <c>search_path</c>.
    /// </para>
    /// <para>
    /// The value comes from the catalog and never from the connection
    /// string, so it carries no credential.
    /// </para>
    /// </remarks>
    public string? ResolvedName { get; }

    /// <summary>
    /// A short, secret-free description of why the check could not be
    /// completed, or <c>null</c> when the check completed.
    /// </summary>
    /// <remarks>
    /// The detail is limited to the exception type and the exception's own
    /// message. It never contains a connection string, a hostname, a port,
    /// a username or a password.
    /// </remarks>
    public string? FailureDetail { get; }

    /// <summary>
    /// Whether the table resolved under the application's effective
    /// <c>search_path</c>.
    /// </summary>
    public bool IsPresent => Status == AiGenerationJobSchemaStatus.Present;
}
