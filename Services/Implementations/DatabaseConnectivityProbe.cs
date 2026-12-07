using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Repos.Models;
using Services.DTOs;
using Services.Interfaces;

namespace Services.Implementations;

/// <summary>
/// The read-only database connectivity probe used by the readiness
/// endpoint.
/// </summary>
/// <remarks>
/// <para>
/// <b>What the check actually does.</b> It asks EF Core whether the
/// underlying provider can open a connection:
/// <c>Database.CanConnectAsync</c>. For the Npgsql provider that opens a
/// physical connection and completes the PostgreSQL startup handshake, so
/// it proves the database is genuinely reachable and accepting
/// connections — not merely that a socket is listening.
/// </para>
/// <para>
/// <b>It is read-only.</b> The check opens a connection and reads. It
/// creates, alters and drops nothing, it writes no row, and it never runs
/// a migration. It does not call <c>Migrate</c>, <c>MigrateAsync</c>,
/// <c>EnsureCreated</c> or <c>EnsureDeleted</c>.
/// </para>
/// <para>
/// <b>It is bounded.</b> The probe applies its own timeout through a
/// linked <see cref="CancellationTokenSource"/>, so the check terminates
/// even when the database is <i>hanging</i> rather than refusing the
/// connection. A hanging TCP connection is the failure mode an unbounded
/// readiness check cannot survive, and it is the reason the timeout is
/// enforced here rather than merely passed to the caller.
/// </para>
/// <para>
/// <b>It never throws for an ordinary negative outcome.</b> A refused
/// connection and an expired timeout are both reported as a result value,
/// so the endpoint decides what to return. Only a programming error
/// throws.
/// </para>
/// <para>
/// <b>No secret reaches the diagnostic.</b> The failure detail is the
/// exception's <i>type</i> only. The exception itself — which may name a
/// host or a port — is handed to the logger, which is the framework's own
/// rendering of it.
/// </para>
/// </remarks>
public sealed class DatabaseConnectivityProbe : IDatabaseConnectivityProbe
{
    private readonly HotWaterGasDBContext _dbContext;
    private readonly IOptions<HealthCheckOptions> _options;
    private readonly ILogger<DatabaseConnectivityProbe> _logger;

    /// <summary>
    /// Construct the probe.
    /// </summary>
    /// <param name="dbContext">The application's database context.</param>
    /// <param name="options">The health check options.</param>
    /// <param name="logger">The logger.</param>
    public DatabaseConnectivityProbe(
        HotWaterGasDBContext dbContext,
        IOptions<HealthCheckOptions> options,
        ILogger<DatabaseConnectivityProbe> logger)
    {
        _dbContext = dbContext;
        _options = options;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<DatabaseConnectivityResult> CheckAsync(
        CancellationToken cancellationToken = default)
    {
        var timeout = TimeSpan.FromSeconds(_options.Value.EffectiveTimeoutSeconds);
        var stopwatch = Stopwatch.StartNew();

        // A linked source is used so the probe's own bound applies
        // alongside the caller's token, and cancelling either one cancels
        // the check.
        using var timeoutSource = new CancellationTokenSource(timeout);
        using var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeoutSource.Token);

        try
        {
            var connected = await _dbContext.Database
                .CanConnectAsync(linkedSource.Token)
                .ConfigureAwait(false);

            stopwatch.Stop();

            if (!connected)
            {
                _logger.LogError(
                    "[Health] The readiness connectivity check could not reach the database. " +
                    "ElapsedMs={ElapsedMs}",
                    stopwatch.ElapsedMilliseconds);

                return new DatabaseConnectivityResult(
                    DatabaseConnectivityStatus.Unreachable,
                    stopwatch.ElapsedMilliseconds,
                    failureDetail: nameof(DatabaseConnectivityStatus.Unreachable));
            }

            _logger.LogInformation(
                "[Health] The readiness connectivity check reached the database. " +
                "ElapsedMs={ElapsedMs}",
                stopwatch.ElapsedMilliseconds);

            return new DatabaseConnectivityResult(
                DatabaseConnectivityStatus.Reachable,
                stopwatch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested)
        {
            // The probe's own bound expired. This is a TIMEOUT, which is
            // deliberately distinct from an unreachable database: the
            // database may well be reachable, but it did not answer within
            // the budget.
            stopwatch.Stop();

            _logger.LogError(
                "[Health] The readiness connectivity check timed out after " +
                "{TimeoutSeconds}s. ElapsedMs={ElapsedMs}",
                _options.Value.EffectiveTimeoutSeconds,
                stopwatch.ElapsedMilliseconds);

            return new DatabaseConnectivityResult(
                DatabaseConnectivityStatus.TimedOut,
                stopwatch.ElapsedMilliseconds,
                failureDetail: nameof(DatabaseConnectivityStatus.TimedOut));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The CALLER cancelled the check. That is not a database
            // failure, so it is not reported as one — it propagates.
            throw;
        }
        catch (Exception ex)
        {
            // The database could not be reached, or the check failed for
            // some other reason. The remedy is a connection fix, not a
            // migration.
            stopwatch.Stop();

            _logger.LogError(
                ex,
                "[Health] The readiness connectivity check failed. The database could not be queried.");

            return new DatabaseConnectivityResult(
                DatabaseConnectivityStatus.Unreachable,
                stopwatch.ElapsedMilliseconds,
                failureDetail: ex.GetType().Name);
        }
    }
}
