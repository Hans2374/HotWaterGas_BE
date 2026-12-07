using Microsoft.Extensions.Options;
using Services.DTOs;
using Services.Interfaces;

namespace HotWaterGas_BE.Config;

/// <summary>
/// The outcome of the AI generation job startup gate.
/// </summary>
/// <remarks>
/// <para>
/// The four outcomes are kept apart on purpose. <see cref="Skipped"/>
/// and <see cref="Passed"/> let the host start; <see cref="MissingTable"/>
/// and <see cref="DatabaseUnreachable"/> block it, but they block it for
/// different reasons and they must not be reported as the same problem.
/// </para>
/// </remarks>
public enum AiGenerationJobStartupOutcome
{
    /// <summary>
    /// The AI job functionality is disabled, so the schema prerequisite
    /// does not apply and the check was not performed.
    /// </summary>
    Skipped = 0,

    /// <summary>
    /// The AI job functionality is enabled and the required table resolves.
    /// </summary>
    Passed = 1,

    /// <summary>
    /// The AI job functionality is enabled and the required table does not
    /// resolve through the application's schema search path.
    /// </summary>
    MissingTable = 2,

    /// <summary>
    /// The AI job functionality is enabled and the check could not be
    /// completed because the database could not be reached.
    /// </summary>
    /// <remarks>
    /// This outcome is never reported as
    /// <see cref="MissingTable"/>. The remedy is a connection fix, not a
    /// migration.
    /// </remarks>
    DatabaseUnreachable = 3,
}

/// <summary>
/// The result of the AI generation job startup gate.
/// </summary>
public sealed class AiGenerationJobStartupResult
{
    /// <summary>
    /// Construct a result.
    /// </summary>
    /// <param name="outcome">The outcome of the gate.</param>
    /// <param name="resolvedName">
    /// The fully qualified name the catalog resolved, or <c>null</c>.
    /// </param>
    /// <param name="failureDetail">
    /// A secret-free description of the failure, or <c>null</c>.
    /// </param>
    public AiGenerationJobStartupResult(
        AiGenerationJobStartupOutcome outcome,
        string? resolvedName = null,
        string? failureDetail = null)
    {
        Outcome = outcome;
        ResolvedName = resolvedName;
        FailureDetail = failureDetail;
    }

    /// <summary>The outcome of the gate.</summary>
    public AiGenerationJobStartupOutcome Outcome { get; }

    /// <summary>
    /// The fully qualified name the catalog resolved, or <c>null</c>.
    /// </summary>
    public string? ResolvedName { get; }

    /// <summary>
    /// A secret-free description of the failure, or <c>null</c>.
    /// </summary>
    public string? FailureDetail { get; }

    /// <summary>
    /// Whether the outcome must stop the host from starting.
    /// </summary>
    public bool IsBlocking =>
        Outcome is AiGenerationJobStartupOutcome.MissingTable
            or AiGenerationJobStartupOutcome.DatabaseUnreachable;
}

/// <summary>
/// The startup gate for the AI generation job subsystem's schema
/// prerequisite.
/// </summary>
/// <remarks>
/// <para>
/// <b>What the gate does.</b> When the AI job functionality is enabled, the
/// gate runs one read-only catalog check to confirm that the required
/// <c>"AiGenerationJobs"</c> table resolves through the application's
/// effective PostgreSQL <c>search_path</c>. If it does not, the host must
/// not start: the alternative is a running backend whose AI job subsystem
/// fails on its first query, with the failure surfacing as a worker error
/// that is swallowed and retried forever.
/// </para>
/// <para>
/// <b>When the gate is skipped.</b> When the AI job functionality is
/// disabled, the table is not a prerequisite and the check is not
/// performed at all. A deployment with the AI subsystem switched off must
/// start even if the table has never been created.
/// </para>
/// <para>
/// <b>The enabled/disabled decision is not made here.</b> The gate reads
/// <see cref="AiGenerationJobOptions.EffectiveJobEnabled"/> — the single
/// place the master-switch/job-switch conjunction is resolved — so the
/// gate can never disagree with the worker about whether the subsystem is
/// running.
/// </para>
/// <para>
/// <b>No secret reaches the diagnostic.</b> The messages name the table and
/// the schema, never the connection string, the host, the port, the user
/// or the password.
/// </para>
/// </remarks>
public sealed class AiGenerationJobStartupGate
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptions<AiGenerationJobOptions> _jobOptions;
    private readonly ILogger<AiGenerationJobStartupGate> _logger;

    /// <summary>
    /// Construct the gate.
    /// </summary>
    /// <param name="scopeFactory">
    /// The scope factory. The validator is scoped, because it depends on
    /// the scoped DbContext, so it is resolved inside a scope the gate
    /// opens and disposes itself.
    /// </param>
    /// <param name="jobOptions">The AI generation job options.</param>
    /// <param name="logger">The logger.</param>
    public AiGenerationJobStartupGate(
        IServiceScopeFactory scopeFactory,
        IOptions<AiGenerationJobOptions> jobOptions,
        ILogger<AiGenerationJobStartupGate> logger)
    {
        _scopeFactory = scopeFactory;
        _jobOptions = jobOptions;
        _logger = logger;
    }

    /// <summary>
    /// Runs the gate.
    /// </summary>
    /// <param name="cancellationToken">A token that cancels the check.</param>
    /// <returns>The outcome of the gate.</returns>
    public async Task<AiGenerationJobStartupResult> RunAsync(
        CancellationToken cancellationToken = default)
    {
        if (!_jobOptions.Value.EffectiveJobEnabled)
        {
            _logger.LogInformation(
                "[AiSchema] The AI generation job subsystem is disabled. " +
                "The schema prerequisite check is skipped and startup is not blocked by it.");

            return new AiGenerationJobStartupResult(AiGenerationJobStartupOutcome.Skipped);
        }

        using var scope = _scopeFactory.CreateScope();

        var validator = scope.ServiceProvider
            .GetRequiredService<IAiGenerationJobSchemaValidator>();

        var result = await validator.CheckAsync(cancellationToken).ConfigureAwait(false);

        return result.Status switch
        {
            AiGenerationJobSchemaStatus.Present => new AiGenerationJobStartupResult(
                AiGenerationJobStartupOutcome.Passed,
                result.ResolvedName),

            AiGenerationJobSchemaStatus.Missing => new AiGenerationJobStartupResult(
                AiGenerationJobStartupOutcome.MissingTable),

            _ => new AiGenerationJobStartupResult(
                AiGenerationJobStartupOutcome.DatabaseUnreachable,
                resolvedName: null,
                failureDetail: result.FailureDetail),
        };
    }

    /// <summary>
    /// Turns a blocking outcome into the startup exception that stops the
    /// host.
    /// </summary>
    /// <param name="result">The gate's outcome.</param>
    /// <returns>
    /// The exception to throw, or <c>null</c> when the outcome must not
    /// stop the host.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The two blocking outcomes produce two different messages, because
    /// they have two different remedies. A missing table needs the
    /// migration that creates it; an unreachable database needs the
    /// connection fixed. The messages say which is which, and neither
    /// carries a credential.
    /// </para>
    /// </remarks>
    public static InvalidOperationException? CreateBlockingException(
        AiGenerationJobStartupResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        return result.Outcome switch
        {
            AiGenerationJobStartupOutcome.MissingTable => new InvalidOperationException(
                "The AI generation job subsystem is enabled, but the required database table " +
                "\"AiGenerationJobs\" does not exist or does not resolve through the " +
                "application's schema search path." +
                Environment.NewLine +
                "The table is mapped without a schema, so it must be reachable through the " +
                "connection's search_path. Apply the migration that creates it, or place the " +
                "schema that contains it on the search_path, then restart the backend."),

            AiGenerationJobStartupOutcome.DatabaseUnreachable => new InvalidOperationException(
                "The AI generation job subsystem is enabled, but its schema check could not " +
                "complete because the database could not be queried." +
                Environment.NewLine +
                "This is a DATABASE CONNECTION failure, not a missing table: the required " +
                "\"AiGenerationJobs\" table may well be present." +
                Environment.NewLine +
                $"The check failed with: {result.FailureDetail ?? "an unknown error"}." +
                Environment.NewLine +
                "Verify that the database is reachable and that the configured connection " +
                "is correct, then restart the backend."),

            _ => null,
        };
    }
}
