namespace Services.DTOs;

/// <summary>
/// The single row returned by the schema probe's catalog statement.
/// </summary>
/// <remarks>
/// <para>
/// The type is public because EF Core materialises the raw query result
/// into it, and its materialiser builds the instance through a compiled
/// expression that requires an accessible constructor and accessible
/// setters. A private nested type would compile and then fail at the
/// first execution of the query.
/// </para>
/// <para>
/// The property names must match the column aliases in
/// <c>AiGenerationJobSchemaProbe.ResolutionSql</c> exactly, because the
/// raw query is not a LINQ query and EF Core maps the result positionally
/// by column name.
/// </para>
/// </remarks>
public sealed class AiGenerationJobSchemaResolution
{
    /// <summary>
    /// The fully qualified name the catalog resolved for the identifier,
    /// or <c>null</c> when the identifier did not resolve.
    /// </summary>
    /// <remarks>
    /// For example, <c>public."AiGenerationJobs"</c>.
    /// </remarks>
    public string? ResolvedName { get; set; }

    /// <summary>
    /// Whether the resolved relation is an ordinary or partitioned table.
    /// </summary>
    /// <remarks>
    /// A resolved <i>view</i> is not a table. The job subsystem needs a
    /// relation it can write to, so a view is treated as missing.
    /// </remarks>
    public bool IsTable { get; set; }
}
