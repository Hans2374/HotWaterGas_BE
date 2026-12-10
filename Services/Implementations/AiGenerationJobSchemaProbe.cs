using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Repos.Models;
using Services.DTOs;
using Services.Interfaces;

namespace Services.Implementations;

/// <summary>
/// The read-only PostgreSQL catalog probe for the AI generation job table.
/// </summary>
/// <remarks>
/// <para>
/// <b>How the resolution is verified.</b> The probe issues exactly one
/// statement, and the statement asks PostgreSQL's own catalog to resolve
/// the identifier <c>"AiGenerationJobs"</c> through the session's effective
/// <c>search_path</c>:
/// </para>
/// <code>
/// to_regclass('"AiGenerationJobs"')
/// </code>
/// <para>
/// <c>to_regclass</c> is the catalog function whose whole job is
/// identifier resolution. It walks the <c>search_path</c> exactly the way
/// an unqualified <c>SELECT</c> would, and it returns the relation's OID
/// when the identifier resolves and <c>NULL</c> when it does not. The
/// quoted spelling matters: the table's name is the quoted PascalCase
/// <c>AiGenerationJobs</c>, and the probe quotes it so that PostgreSQL
/// does not fold it to lower case and look for a table that does not
/// exist.
/// </para>
/// <para>
/// <b>Why this proves resolution and not merely existence.</b> A
/// table-existence query that names a schema — for example
/// <c>SELECT 1 FROM pg_class WHERE relname = 'AiGenerationJobs'</c> —
/// would succeed even when the table sits in a schema that is not on the
/// application's <c>search_path</c>, and would therefore report the
/// subsystem as healthy while every unqualified statement the job service
/// issues fails with "relation does not exist". This probe cannot make
/// that mistake: it resolves the identifier the way the application does,
/// so a table outside the <c>search_path</c> is reported as
/// <b>missing</b>, which is the truthful answer.
/// </para>
/// <para>
/// <b>No schema is hard-coded.</b> The statement never mentions
/// <c>public</c>. The schema the table is found in is discovered, not
/// assumed, and it is reported back to the caller.
/// </para>
/// <para>
/// <b>The check writes nothing.</b> It is a single <c>SELECT</c>. It
/// creates, alters and drops nothing, it writes no row, and it never runs
/// a migration. It does not call <c>Migrate</c>, <c>MigrateAsync</c> or
/// <c>EnsureCreated</c>.
/// </para>
/// <para>
/// <b>The probe is registered as scoped</b>, because it depends on the
/// scoped <see cref="HotWaterGasDBContext"/>, and the startup gate
/// resolves it inside a scope of its own.
/// </para>
/// </remarks>
public sealed class AiGenerationJobSchemaProbe : IAiGenerationJobSchemaProbe
{
    /// <summary>
    /// The identifier the application resolves.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the quoted PascalCase name, and it matches the EF Core
    /// mapping in <c>HotWaterGasDBContext</c> — <c>entity.ToTable(
    /// "AiGenerationJobs")</c> with no schema — and the unqualified
    /// <c>"AiGenerationJobs"</c> references in the job service's raw
    /// SQL. The probe therefore checks the very identifier the
    /// application uses, not a spelling of its own.
    /// </para>
    /// </remarks>
    public const string TableIdentifier = "AiGenerationJobs";

    /// <summary>
    /// The read-only catalog statement the probe issues.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The statement selects two columns from one row:
    /// </para>
    /// <list type="bullet">
    /// <item><description>
    /// <c>ResolvedName</c> — the fully qualified name the catalog
    /// resolved, or <c>NULL</c> when the identifier did not resolve.
    /// </description></item>
    /// <item><description>
    /// <c>IsTable</c> — whether the resolved relation is an ordinary or
    /// partitioned table. A resolved <i>view</i> is reported as missing,
    /// because the job subsystem needs a table it can write to.
    /// </description></item>
    /// </list>
    /// <para>
    /// The statement contains no DDL and no DML, and it mentions no
    /// schema by name.
    /// </para>
    /// </remarks>
    public const string ResolutionSql = """
        SELECT
            to_regclass('"AiGenerationJobs"')::text AS "ResolvedName",
            EXISTS (
                SELECT 1
                FROM pg_class c
                WHERE c.oid = to_regclass('"AiGenerationJobs"')
                  AND c.relkind IN ('r', 'p')
            ) AS "IsTable"
        """;

    private readonly HotWaterGasDBContext _dbContext;
    private readonly ILogger<AiGenerationJobSchemaProbe> _logger;

    /// <summary>
    /// Construct the probe.
    /// </summary>
    /// <param name="dbContext">The application's database context.</param>
    /// <param name="logger">The logger.</param>
    public AiGenerationJobSchemaProbe(
        HotWaterGasDBContext dbContext,
        ILogger<AiGenerationJobSchemaProbe> logger)
    {
        _dbContext = dbContext;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<string?> ResolveAsync(CancellationToken cancellationToken = default)
    {
        // The statement returns exactly one row, so the result is
        // materialised rather than composed. EF Core's FirstOrDefault
        // over a raw query is subject to its "deterministic ordering"
        // requirement, and this statement needs no ordering: it is a
        // single-row aggregate over the catalog.
        var rows = await _dbContext.Database
            .SqlQueryRaw<AiGenerationJobSchemaResolution>(ResolutionSql)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var resolution = rows.Count > 0 ? rows[0] : null;

        if (resolution is null || !resolution.IsTable || string.IsNullOrWhiteSpace(resolution.ResolvedName))
        {
            _logger.LogError(
                "[AiSchema] The required table \"{TableIdentifier}\" does not resolve " +
                "through the application's schema search path. The AI generation job " +
                "subsystem cannot run until the table exists.",
                TableIdentifier);

            return null;
        }

        _logger.LogInformation(
            "[AiSchema] The table \"{TableIdentifier}\" resolved as {ResolvedName}. " +
            "The AI generation job subsystem's schema prerequisite is satisfied.",
            TableIdentifier,
            resolution.ResolvedName);

        return resolution.ResolvedName;
    }
}
