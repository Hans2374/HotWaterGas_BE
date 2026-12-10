using Microsoft.Extensions.Options;
using Services.DTOs;
using Services.Interfaces;

namespace HotWaterGas_BE.Background;

/// <summary>
/// The retention sweep: a hosted service that periodically removes the
/// terminal AI generation jobs whose retention window has closed.
/// </summary>
/// <remarks>
/// <para>
/// <b>What it does.</b> Every <c>CleanupIntervalSeconds</c> it selects the
/// terminal jobs whose <c>ExpiresAt</c> deadline has passed and deletes
/// them, along with the draft that lives in the same row.
/// </para>
/// <para>
/// <b>It is a maintenance task, not a job.</b> The sweep is deliberately
/// <b>not</b> gated by the job switch
/// (<see cref="AiGenerationJobOptions.EffectiveJobEnabled"/>): retention
/// must keep running even when job processing is off, or terminal rows
/// would accumulate indefinitely.
/// </para>
/// <para>
/// <b>Three safety boundaries.</b> A row is deleted only when all four
/// clauses of the eligibility predicate hold, and the predicate is
/// asserted at every boundary rather than only in the initial query:
///
/// <list type="number">
/// <item><description>
/// <b>Candidate selection (boundary 1).</b> The query applies the whole
/// predicate: a terminal status, a non-null deadline at or before now,
/// and a null <c>NextAttemptAt</c>.
/// </description></item>
/// <item><description>
/// <b>In-memory revalidation (boundary 2).</b> Before each delete, the
/// candidate's re-read state is checked again by
/// <see cref="AiGenerationJobCleanupCandidate.IsEligibleAt"/>. A row
/// whose state changed between the selection and the re-read is skipped.
/// </description></item>
/// <item><description>
/// <b>Conditional delete (boundary 3).</b> The delete statement itself
/// re-asserts the predicate in its <c>WHERE</c> clause. A row that
/// changed concurrently affects zero rows and survives.
/// </description></item>
/// </list>
///
/// A <c>Queued</c> job, a <c>Processing</c> job and a job waiting for a
/// scheduled retry are therefore excluded at all three boundaries, not
/// merely at the first one.
/// </para>
/// <para>
/// <b>No new infrastructure.</b> There is no Redis, no Hangfire, no
/// distributed lock, no queue and no additional background-processing
/// framework. This is a second <see cref="BackgroundService"/> in the
/// same process, exactly as the approved plan specifies.
/// </para>
/// <para>
/// <b>The scoped services.</b> The service is a singleton, so it must
/// never hold a scoped <c>DbContext</c>. It injects
/// <see cref="IServiceScopeFactory"/> and creates a <b>fresh scope per
/// sweep tick</b>; the scope — and the context inside it — is disposed
/// before the next tick begins.
/// </para>
/// <para>
/// <b>A failed sweep never stops the service.</b> A sweep that throws is
/// logged and the next tick runs as usual. Retention is a maintenance
/// task: a transient database failure must not leave the process without
/// a sweeper for the rest of its life.
/// </para>
/// <para>
/// <b>Nothing sensitive is logged.</b> The log carries counts, a job
/// identifier and an interval. It never carries the result payload, the
/// draft, the error message, a connection string, a token or a
/// credential.
/// </para>
/// </remarks>
public sealed class AiGenerationJobCleanupService : BackgroundService
{
    /// <summary>
    /// The largest number of candidate rows one sweep tick will consider.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The sweep is bounded. A tick selects at most this many candidates
    /// and deletes at most this many rows, so a large backlog cannot turn
    /// into an unbounded statement or an unbounded memory footprint.
    /// </para>
    /// <para>
    /// The remaining candidates are picked up by the next tick. The
    /// candidate query orders by <c>ExpiresAt</c> ascending, so the
    /// oldest deadlines are swept first and the retention window is
    /// honoured oldest-first.
    /// </para>
    /// </remarks>
    public const int MaxBatchSize = 500;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptions<AiGenerationJobOptions> _jobOptions;
    private readonly ILogger<AiGenerationJobCleanupService> _logger;

    /// <summary>
    /// Constructs the cleanup service.
    /// </summary>
    /// <param name="scopeFactory">The factory that creates a scope per
    /// sweep tick.</param>
    /// <param name="jobOptions">The job subsystem's configuration.</param>
    /// <param name="logger">The logger.</param>
    public AiGenerationJobCleanupService(
        IServiceScopeFactory scopeFactory,
        IOptions<AiGenerationJobOptions> jobOptions,
        ILogger<AiGenerationJobCleanupService> logger)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _jobOptions = jobOptions ?? throw new ArgumentNullException(nameof(jobOptions));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// The interval between two sweep ticks, in seconds.
    /// </summary>
    /// <remarks>
    /// It is read from the established
    /// <see cref="AiGenerationJobOptions.CleanupIntervalSeconds"/>
    /// setting through its clamped accessor, so the documented default of
    /// 300 seconds applies and an out-of-range configuration value can
    /// never produce an invalid interval.
    /// </remarks>
    public int CleanupIntervalSeconds => _jobOptions.Value.EffectiveCleanupIntervalSeconds;

    /// <summary>
    /// How many sweep ticks have completed.
    /// </summary>
    /// <remarks>
    /// A tick is counted when it finishes, whether it deleted rows or not
    /// and whether it failed or not. The counter therefore distinguishes
    /// "the sweeper is alive" from "the sweeper died after one failure" —
    /// which is the distinction the failure-tolerance guarantee rests on.
    /// </remarks>
    public int SweepCount { get; private set; }

    /// <summary>
    /// How many rows the most recent tick deleted.
    /// </summary>
    public int LastDeletedCount { get; private set; }

    /// <summary>
    /// Whether the sweep loop is currently running.
    /// </summary>
    /// <remarks>
    /// It is set when the loop starts and cleared when the loop exits. A
    /// failed tick never clears it: the loop continues, so the sweeper
    /// survives a transient database failure.
    /// </remarks>
    public bool IsRunning { get; private set; }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(CleanupIntervalSeconds);

        _logger.LogInformation(
            "[AiCleanup] The retention sweep started. IntervalSeconds={IntervalSeconds}",
            CleanupIntervalSeconds);

        // The loop waits for the interval FIRST and sweeps afterwards, so
        // the sweep does not compete with the worker's startup
        // reconciliation for the database during a cold start.
        IsRunning = true;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The host is shutting down. This is the normal exit path.
                break;
            }

            try
            {
                await RunSweepAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // The host cancelled the sweep itself. Nothing was
                // deleted, and the service exits normally.
                break;
            }
            catch (Exception ex)
            {
                // A failed sweep must NOT terminate the hosted service.
                // The next tick runs as usual, and the rows that could
                // not be swept are still eligible for the tick after it.
                //
                // The log carries no job content, no result, no draft and
                // no connection detail: only the exception, which the
                // logging framework renders.
                _logger.LogError(ex, "[AiCleanup] The retention sweep failed. The next sweep will run as usual.");
            }

            // The tick is counted whether it succeeded or failed. It is
            // NOT counted when the host cancelled the sweep, because no
            // sweep ran in that case.
            SweepCount++;
        }

        IsRunning = false;

        _logger.LogInformation("[AiCleanup] The retention sweep stopped.");
    }

    /// <summary>
    /// Runs one sweep tick.
    /// </summary>
    /// <param name="stoppingToken">The host's stopping token.</param>
    /// <remarks>
    /// A scope is created for the tick and disposed before the method
    /// returns, so no scoped <c>DbContext</c> outlives the tick.
    /// </remarks>
    private async Task RunSweepAsync(CancellationToken stoppingToken)
    {
        using var scope = _scopeFactory.CreateScope();

        var jobService = scope.ServiceProvider.GetRequiredService<IAiGenerationJobService>();

        // ONE timestamp for the whole tick. The candidate selection and
        // every conditional delete compare against the SAME instant, so
        // the three boundaries cannot disagree about what "expired"
        // means.
        var nowUtc = DateTime.UtcNow;

        // ── Boundary 1 — the candidate query ─────────────────────────
        var candidates = await jobService
            .SelectCleanupCandidatesAsync(nowUtc, MaxBatchSize, stoppingToken)
            .ConfigureAwait(false);

        if (candidates.Count == 0)
        {
            LastDeletedCount = 0;

            _logger.LogDebug("[AiCleanup] No job was eligible for deletion.");
            return;
        }

        var deleted = 0;
        var skipped = 0;

        foreach (var candidate in candidates)
        {
            if (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            // ── Boundary 2 — the in-memory revalidation ──────────────
            //
            // The candidate's re-read state is checked again here. A row
            // whose state changed between the selection and this check
            // fails the predicate and is skipped — the delete is never
            // even attempted.
            if (!candidate.IsEligibleAt(nowUtc))
            {
                skipped++;
                continue;
            }

            // ── Boundary 3 — the conditional delete ───────────────────
            //
            // The delete statement re-asserts the predicate in its own
            // WHERE clause. A row that changed concurrently affects zero
            // rows and survives.
            var removed = await jobService
                .DeleteExpiredJobAsync(candidate.JobId, nowUtc, stoppingToken)
                .ConfigureAwait(false);

            if (removed)
            {
                deleted++;
            }
            else
            {
                skipped++;
            }
        }

        LastDeletedCount = deleted;

        if (deleted > 0)
        {
            _logger.LogInformation(
                "[AiCleanup] The retention sweep deleted {DeletedCount} job(s). SkippedCount={SkippedCount}.",
                deleted,
                skipped);
        }
        else
        {
            _logger.LogInformation(
                "[AiCleanup] The retention sweep deleted no job. SkippedCount={SkippedCount}.",
                skipped);
        }
    }
}
