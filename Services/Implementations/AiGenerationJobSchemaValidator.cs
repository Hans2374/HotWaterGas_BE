using Microsoft.Extensions.Logging;
using Services.DTOs;
using Services.Interfaces;

namespace Services.Implementations;

/// <summary>
/// Turns the schema probe's answer into a startup decision.
/// </summary>
/// <remarks>
/// <para>
/// <b>The decision lives here, not in the database access.</b> The three
/// outcomes — present, missing, unreachable — are derived from what the
/// probe reports: a resolved name means present, a null name means
/// missing, and a thrown exception means unreachable. Keeping the
/// decision in its own type is what allows it to be tested offline,
/// without a live PostgreSQL instance.
/// </para>
/// <para>
/// <b>A connection failure is never reported as a missing table.</b> The
/// two are separate branches, not one branch with a shared fallback. A
/// thrown exception produces
/// <see cref="AiGenerationJobSchemaStatus.Unreachable"/>, and only a
/// probe that completed and found nothing produces
/// <see cref="AiGenerationJobSchemaStatus.Missing"/>.
/// </para>
/// <para>
/// <b>No secret reaches the diagnostic.</b> The failure detail is the
/// exception's <i>type</i> only. The exception itself — which may name a
/// host or a port — is handed to the logger, which is the framework's own
/// rendering of it, and the returned result stays free of connection
/// detail.
/// </para>
/// </remarks>
public sealed class AiGenerationJobSchemaValidator : IAiGenerationJobSchemaValidator
{
    private readonly IAiGenerationJobSchemaProbe _probe;
    private readonly ILogger<AiGenerationJobSchemaValidator> _logger;

    /// <summary>
    /// Construct the validator.
    /// </summary>
    /// <param name="probe">The read-only catalog probe.</param>
    /// <param name="logger">The logger.</param>
    public AiGenerationJobSchemaValidator(
        IAiGenerationJobSchemaProbe probe,
        ILogger<AiGenerationJobSchemaValidator> logger)
    {
        _probe = probe;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<AiGenerationJobSchemaResult> CheckAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            var resolvedName = await _probe.ResolveAsync(cancellationToken).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(resolvedName))
            {
                // The probe completed and the identifier did not resolve.
                // This is the "missing" outcome, and it is deliberately
                // distinct from the "unreachable" outcome below.
                return new AiGenerationJobSchemaResult(AiGenerationJobSchemaStatus.Missing);
            }

            return new AiGenerationJobSchemaResult(
                AiGenerationJobSchemaStatus.Present,
                resolvedName);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The caller cancelled the check. That is not a schema
            // failure, so it is not reported as one — it propagates.
            throw;
        }
        catch (Exception ex)
        {
            // The database could not be reached, or the catalog query
            // failed for some other reason. This is reported distinctly
            // from a missing table: the remedy is a connection fix, not a
            // migration.
            _logger.LogError(
                ex,
                "[AiSchema] The AI generation job schema check could not be completed. " +
                "The database could not be queried.");

            return new AiGenerationJobSchemaResult(
                AiGenerationJobSchemaStatus.Unreachable,
                resolvedName: null,
                failureDetail: ex.GetType().Name);
        }
    }
}
