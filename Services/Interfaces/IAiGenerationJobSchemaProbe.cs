namespace Services.Interfaces;

/// <summary>
/// Resolves the AI generation job table through the application's
/// effective PostgreSQL schema resolution.
/// </summary>
/// <remarks>
/// <para>
/// <b>The probe is the seam between the decision and the database.</b> The
/// startup gate's decision — present, missing, or unreachable — is a
/// pure function of what this probe reports, so keeping the database
/// access behind this interface is what lets the decision be tested
/// offline, without a live PostgreSQL instance.
/// </para>
/// <para>
/// <b>The probe is read-only.</b> An implementation must never create,
/// alter, repair or delete a database object, never write a row, and never
/// run a migration. It asks PostgreSQL's catalog a question and reports
/// the answer.
/// </para>
/// </remarks>
public interface IAiGenerationJobSchemaProbe
{
    /// <summary>
    /// Resolves the AI generation job table.
    /// </summary>
    /// <param name="cancellationToken">A token that cancels the probe.</param>
    /// <returns>
    /// The fully qualified name PostgreSQL resolved for the table — for
    /// example <c>public."AiGenerationJobs"</c> — when the identifier
    /// resolves to a table through the session's effective
    /// <c>search_path</c>; or <c>null</c> when the identifier does not
    /// resolve, or resolves to something that is not a table.
    /// </returns>
    /// <exception cref="Exception">
    /// The database could not be reached, or the catalog query failed. The
    /// caller must treat this as a <b>connection</b> failure and must not
    /// report it as a missing table.
    /// </exception>
    Task<string?> ResolveAsync(CancellationToken cancellationToken = default);
}
