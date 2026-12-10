using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Services.DTOs;
using Services.Implementations;
using Services.Interfaces;

namespace HotWaterGas_BE.Background;

/// <summary>
/// The single background worker that executes the asynchronous AI
/// description-generation jobs.
/// </summary>
/// <remarks>
/// <para>
/// <b>One job at a time, globally.</b> The worker is a singleton hosted
/// service with one sequential loop: it claims a job, processes it to
/// completion (or to a cancellation, or to a backoff), and only then
/// looks for the next one. That is what makes "one global generation at
/// a time" true <i>within one process</i>. Across processes it is true
/// only because exactly one backend instance runs the worker — a
/// deployment constraint, not a property of this code.
/// </para>
/// <para>
/// <b>No scope is held across the upstream call.</b> The worker injects
/// only the scope <i>factory</i>, never a scoped service. Every database
/// operation opens its own short-lived scope, and the scope that read
/// the job's parameters is disposed <b>before</b> the upstream call
/// begins. A <see cref="HotWaterGasDBContext"/> — and therefore a pooled
/// database connection — is never held across a 15-to-300-second
/// inference.
/// </para>
/// <para>
/// <b>The upstream token is the worker's own drain token, linked to the
/// user-cancellation signal.</b> It is never the host's
/// <c>stoppingToken</c>. A user-requested cancellation is propagated to
/// the upstream through a <b>separate</b> signal, which the worker
/// observes by polling the durable <c>CancelRequested</c> flag while the
/// upstream request is in flight. When the flag is set, the upstream
/// request is aborted: the .NET client abandons the request, the Python
/// service observes the disconnect and aborts its own generation, and the
/// Ollama stream is closed. The Ollama <i>process</i> is never killed and
/// never restarted — only the one request is dropped.
/// </para>
/// <para>
/// <b>The slot is held across the whole upstream request</b>, including
/// the request whose result is about to be discarded because a
/// cancellation was requested. Releasing it earlier would let a second
/// generation start while the orphaned inference was still running.
/// The slot is released only after the upstream request has genuinely
/// returned and the terminal write has landed.
/// </para>
/// <para>
/// <b>The stage is truthful.</b> <c>Stage</c> is <c>FetchingData</c> for
/// the entire duration of the combined upstream request and is never
/// advanced. The backend cannot observe whether Python has started the
/// Steam retrieval, finished it, or begun the model inference, so it
/// never asserts that it has.
/// </para>
/// </remarks>
public sealed class AiGenerationWorker : BackgroundService
{
    /// <summary>
    /// The drain lifecycle's phases.
    /// </summary>
    /// <remarks>
    /// The four phases are deliberately distinct. In particular,
    /// <see cref="CancelRequested"/> does <b>not</b> mean the upstream
    /// stopped, and <see cref="Completed"/> does <b>not</b> mean the
    /// cancellation callbacks finished.
    /// </remarks>
    private enum DrainPhase
    {
        /// <summary>No drain CTS exists; no generation is in flight.</summary>
        None,

        /// <summary>A drain CTS is published; the upstream request is in flight.</summary>
        Active,

        /// <summary>
        /// Cancellation has been <b>requested</b>; the upstream may still be
        /// unwinding.
        /// </summary>
        CancelRequested,

        /// <summary>
        /// The upstream operation has <b>actually completed</b>; the result
        /// is in hand.
        /// </summary>
        Completed,
    }

    /// <summary>
    /// The progress message written alongside the <c>FetchingData</c> stage.
    /// </summary>
    /// <remarks>
    /// It describes the backend's own activity, not the upstream's
    /// internal state. It must never say that the model is generating —
    /// that would imply the inference has begun, which the backend cannot
    /// know — and it must never say that Steam retrieval is happening,
    /// which would name the wrong step.
    /// </remarks>
    public const string UpstreamRequestProgressMessage =
        "Running the AI generation request (Steam evidence retrieval and description generation). Please wait.";

    /// <summary>
    /// The progress message written when a job is waiting for its retry.
    /// </summary>
    public const string RetryWaitingProgressMessage =
        "The AI service did not respond in time. Retrying — next attempt at {nextAttemptAt}.";

    /// <summary>
    /// How long the worker waits for a persistence write, in seconds,
    /// before giving up on it.
    /// </summary>
    /// <remarks>
    /// This is the per-write budget <c>P</c>. It is finite so that a
    /// stuck database cannot hold the shutdown open indefinitely. A write
    /// that exceeds it leaves the row exactly as it was — still
    /// <c>Processing</c> — and the next start's reconciliation resolves
    /// it.
    /// </remarks>
    public const int PersistenceBudgetSeconds = 10;

    /// <summary>
    /// The allowance, in seconds, for the shutdown callbacks that run
    /// before the worker's own.
    /// </summary>
    /// <remarks>
    /// <c>ApplicationLifetime.StopApplication()</c> runs the whole
    /// <c>ApplicationStopping</c> callback set synchronously, with no
    /// timeout. A callback registered before the worker's therefore
    /// consumes an unknown, bounded-in-practice slice of the host's
    /// shutdown budget. This allowance reserves room for it.
    /// </remarks>
    public const int ShutdownCallbackAllowanceSeconds = 2;

    /// <summary>
    /// The safety jitter, in seconds, subtracted from the drain's budget.
    /// </summary>
    /// <remarks>
    /// It exists so that the outcome's persistence has room to land
    /// before the host's own deadline expires.
    /// </remarks>
    public const int DrainSafetyJitterSeconds = 1;

    /// <summary>
    /// How often the worker checks the durable <c>CancelRequested</c> flag
    /// while an upstream request is in flight, in milliseconds.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The flag is the **durable** source of truth for a user-requested
    /// cancellation, and it lives in the database. The worker therefore
    /// has to look at it periodically while the upstream request is in
    /// flight: there is no in-process notification path from the HTTP
    /// cancel endpoint to the running worker, and inventing one would
    /// mean a second, unsynchronised cancellation channel.
    /// </para>
    /// <para>
    /// The interval is short enough that a cancellation takes effect
    /// promptly, and long enough that the polling is negligible next to
    /// a local model's own generation time.
    /// </para>
    /// </remarks>
    public const int UserCancellationPollIntervalMilliseconds = 500;

    /// <summary>
    /// The worker's own critical-section lock.
    /// </summary>
    /// <remarks>
    /// <b>Two invariants govern it.</b>
    /// <list type="number">
    ///   <item><description>
    ///   <b>No CTS operation is ever performed while it is held.</b> No
    ///   <c>CancelAfter</c>, no <c>Cancel</c>, no <c>CancelAsync</c>, no
    ///   <c>Dispose</c>. Every CTS operation follows the
    ///   decide-under-lock / execute-outside-lock split.
    ///   </description></item>
    ///   <item><description>
    ///   <b>No lock is held across an <c>await</c>.</b> Every critical
    ///   section is straight-line code.
    ///   </description></item>
    /// </list>
    /// </remarks>
    private readonly object _gate = new();

    // ── The drain state, all guarded by _gate ──────────────────────────

    private DrainPhase _drainPhase = DrainPhase.None;

    /// <summary>
    /// The drain CTS. <b>Never read outside <c>_gate</c>.</b> It is
    /// captured under the lock and used only as a local variable
    /// afterwards.
    /// </summary>
    private CancellationTokenSource? _drainCts;

    /// <summary>
    /// The number of operations currently in flight against the drain CTS.
    /// </summary>
    /// <remarks>
    /// It changes only through the documented ownership lifecycle: it is
    /// incremented under <c>_gate</c> before the lock is released, and
    /// decremented in a <c>finally</c> on every path. It is never reset
    /// to zero at a phase transition.
    /// </remarks>
    private int _ctsUsers;

    /// <summary>
    /// The drain CTSs of the generations that have finished but whose
    /// ownership may not yet have been released.
    /// </summary>
    /// <remarks>
    /// <b>The worker processes one job at a time, but the worker may
    /// process many.</b> Each generation publishes its own drain CTS, and
    /// each must be disposed once its own ownership has been released. The
    /// retired CTSs are held here so that a generation whose cancellation
    /// observer is still running is not disposed while its callback is in
    /// flight — the same guarantee the field-level predicate gives for the
    /// current CTS.
    /// </remarks>
    private readonly List<CancellationTokenSource> _retiredDrainCts = new();

    /// <summary>Whether the execution loop has actually unwound.</summary>
    private bool _loopDone;

    /// <summary>Whether the shutdown has been accepted. The M1 one-shot guard.</summary>
    private bool _shutdownAccepted;

    /// <summary>
    /// The number of database operations that have been admitted but have
    /// not yet finished.
    /// </summary>
    /// <remarks>
    /// The operations admitted <b>before</b> the host deadline was
    /// accepted are accounted for explicitly: they are already inside
    /// their own bounded write, and the deadline's cancellation reaches
    /// them through the linked token.
    /// </remarks>
    private int _admittedOperations;

    /// <summary>
    /// Whether the host deadline has been accepted.
    /// </summary>
    /// <remarks>
    /// Once this is <see langword="true"/>, no new database operation may
    /// be admitted and no new scope may be created. It is set under
    /// <c>_gate</c>, and the admission decision is made under the
    /// <b>same</b> lock, so the two decisions are totally ordered.
    /// </remarks>
    private bool _hostDeadlineAccepted;

    // ── The signals ────────────────────────────────────────────────────

    /// <summary>
    /// The worker's own loop-completion signal.
    /// </summary>
    /// <remarks>
    /// <b>This is the only evidence that the execution loop has
    /// unwound.</b> <c>base.StopAsync()</c> returning is <b>not</b>
    /// evidence: it means <i>either</i> the loop finished <i>or</i> the
    /// shared deadline fired.
    /// </remarks>
    private readonly TaskCompletionSource<bool> _loopCompleted =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Signalled when the shared host deadline has expired.
    /// </summary>
    private readonly TaskCompletionSource<bool> _deadlineExpired =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Signalled when every registered cancellation callback on the drain
    /// CTS has completed.
    /// </summary>
    /// <remarks>
    /// It does <b>not</b> mean the upstream request has returned, and it
    /// does <b>not</b> mean the worker loop has unwound.
    /// </remarks>
    private readonly TaskCompletionSource<bool> _drainCancellationCompleted =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Wakes the claim loop when the shutdown begins.
    /// </summary>
    private readonly TaskCompletionSource<bool> _shutdownSignal =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    // ── The CTSs and the timer ──────────────────────────────────────────

    /// <summary>
    /// The host-deadline CTS. Created once, in the constructor, and owned
    /// by the worker.
    /// </summary>
    /// <remarks>
    /// Its <b>token is captured once</b>, into
    /// <see cref="_hostDeadlineToken"/>. The token is never read again
    /// after the CTS may have been disposed.
    /// </remarks>
    private readonly CancellationTokenSource _hostDeadlineCts;

    /// <summary>
    /// The host-deadline token, captured once in the constructor.
    /// </summary>
    private readonly CancellationToken _hostDeadlineToken;

    /// <summary>
    /// The worker-owned one-shot drain timer.
    /// </summary>
    /// <remarks>
    /// <b>The drain CTS carries no timer of its own.</b> The budget is
    /// enforced by this timer, whose callback enters the worker's own
    /// cancellation path. That is what makes the drain CTS's cancellation
    /// accounting structural rather than tolerated: every cancellation
    /// passes through <see cref="RequestDrainCancellation"/>, so the
    /// ownership counter can never read zero while a callback is still
    /// running.
    /// </remarks>
    private readonly Timer _drainTimer;

    // ── The dependencies ───────────────────────────────────────────────

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IProductAiDescriptionGenerator _generator;
    private readonly IAiGenerationNotifier _notifier;
    private readonly IOptions<AiGenerationJobOptions> _jobOptions;
    private readonly IOptions<ProductAiDescriptionOptions> _upstreamOptions;
    private readonly IOptions<HostOptions> _hostOptions;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<AiGenerationWorker> _logger;

    /// <summary>
    /// The JSON options used to serialise the generation result into the
    /// job's <c>jsonb</c> column.
    /// </summary>
    /// <remarks>
    /// The snake_case policy matches the upstream contract's own casing,
    /// so the persisted payload reads exactly like the upstream's answer.
    /// </remarks>
    private static readonly JsonSerializerOptions ResultJsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    /// <summary>
    /// Construct the worker.
    /// </summary>
    /// <param name="scopeFactory">The scope factory. The worker never
    /// injects a scoped service itself.</param>
    /// <param name="generator">The upstream generation capability.</param>
    /// <param name="notifier">The notification capability. It is a
    /// singleton, like the worker itself.</param>
    /// <param name="jobOptions">The job subsystem's options.</param>
    /// <param name="upstreamOptions">The shared upstream connection's
    /// options, for the upstream's own timeout.</param>
    /// <param name="hostOptions">The host's options, for the shutdown
    /// timeout.</param>
    /// <param name="lifetime">The application lifetime, for the M1
    /// shutdown signal.</param>
    /// <param name="logger">The logger.</param>
    public AiGenerationWorker(
        IServiceScopeFactory scopeFactory,
        IProductAiDescriptionGenerator generator,
        IAiGenerationNotifier notifier,
        IOptions<AiGenerationJobOptions> jobOptions,
        IOptions<ProductAiDescriptionOptions> upstreamOptions,
        IOptions<HostOptions> hostOptions,
        IHostApplicationLifetime lifetime,
        ILogger<AiGenerationWorker> logger)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _generator = generator ?? throw new ArgumentNullException(nameof(generator));
        _notifier = notifier ?? throw new ArgumentNullException(nameof(notifier));
        _jobOptions = jobOptions ?? throw new ArgumentNullException(nameof(jobOptions));
        _upstreamOptions = upstreamOptions ?? throw new ArgumentNullException(nameof(upstreamOptions));
        _hostOptions = hostOptions ?? throw new ArgumentNullException(nameof(hostOptions));
        _lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        // The host-deadline CTS is created ONCE, here. Its token is
        // captured ONCE, here. The token is never read again after the
        // CTS may have been disposed.
        _hostDeadlineCts = new CancellationTokenSource();
        _hostDeadlineToken = _hostDeadlineCts.Token;

        // The drain timer is created ONCE, here, disarmed. It is used as a
        // one-shot: it is armed at M1 and fires once.
        _drainTimer = new Timer(
            static state => ((AiGenerationWorker)state!).OnDrainTimerExpired(),
            this,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);

        // ── M1: the shutdown-signal handler ────────────────────────────
        //
        // This is the worker's only way to learn that the shutdown has
        // begun before the host's stop loop starts. It is registered
        // LAST among the worker's own registrations so that it runs
        // FIRST among them when the shared token fires (callbacks run
        // synchronously in LIFO order).
        _lifetime.ApplicationStopping.Register(OnApplicationStopping);
    }

    /// <summary>
    /// Whether the shutdown has been accepted.
    /// </summary>
    /// <remarks>
    /// The read is performed under <c>_gate</c>, so it cannot observe a
    /// half-completed M1 transition.
    /// </remarks>
    private bool IsShutdownAccepted()
    {
        lock (_gate)
        {
            return _shutdownAccepted;
        }
    }

    /// <summary>
    /// The worker loop.
    /// </summary>
    /// <param name="stoppingToken">The host's stopping token.</param>
    /// <remarks>
    /// <b>The token is used only to stop claiming.</b> It is never passed
    /// to the upstream generation call.
    /// </remarks>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // ── 1. Startup reconciliation — ONCE, before the loop ─────
            //
            // It runs before the claim loop begins, so it can never fail a
            // job the current process has claimed. A queued job —
            // including one waiting for a retry — is left untouched.
            await ReconcileInterruptedJobsAsync(stoppingToken);

            // ── 2. The claim loop ───────────────────────────────────────
            //
            // The loop stops when EITHER the host's stopping token is
            // cancelled OR the shutdown has been accepted by the M1
            // callback. The second condition matters because the M1
            // callback runs BEFORE the host cancels the stopping token:
            // without it there would be a window in which the shutdown
            // had begun but the worker still claimed a new job.
            while (!stoppingToken.IsCancellationRequested && !IsShutdownAccepted())
            {
                var claimed = await TryClaimAndProcessAsync(stoppingToken);

                if (!claimed)
                {
                    // Nothing was claimable. Delay for the poll interval
                    // and try again. The delay is bounded by the
                    // shutdown signal so a stopping host is not held here.
                    await DelayForPollIntervalAsync(stoppingToken);
                }
            }

            _logger.LogInformation("[AiWorker] The claim loop ended. StoppingTokenCancelled={Cancelled}",
                stoppingToken.IsCancellationRequested);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _logger.LogInformation("[AiWorker] The worker loop was cancelled by the host.");
        }
        catch (Exception ex)
        {
            // An unexpected failure must not take the process down. The
            // loop is finished either way; the host decides what to do.
            _logger.LogError(ex, "[AiWorker] The worker loop ended with an unexpected failure.");
        }
        finally
        {
            // The loop has ACTUALLY unwound. This is the only evidence the
            // worker has of its own completion.
            lock (_gate)
            {
                _loopDone = true;
            }

            TryDisposeDrainCts();

            _loopCompleted.TrySetResult(true);
        }
    }

    /// <summary>
    /// Stops the worker, waiting for the loop to finish or for the shared
    /// deadline to expire.
    /// </summary>
    /// <param name="cancellationToken">The host's shared shutdown token.</param>
    /// <remarks>
    /// <b>The backstop is registered AFTER <c>base.StopAsync</c> is
    /// called.</b> Cancellation-token callbacks run synchronously in LIFO
    /// order, and <c>base.StopAsync</c> registers its own callback
    /// synchronously before its first incomplete await — so a
    /// registration made afterwards runs first. The drain CTS is therefore
    /// cancelled before base's own callback can let base's
    /// <c>StopAsync</c> return early.
    /// </remarks>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);

        // The shared-deadline backstop. It cancels the drain and records
        // that the deadline expired, so the wait below can end either way.
        using var registration = cancellationToken.Register(OnSharedDeadline);

        // Wait for EITHER the loop to unwind OR the deadline to expire.
        await Task.WhenAny(_loopCompleted.Task, _deadlineExpired.Task).ConfigureAwait(false);

        if (_deadlineExpired.Task.IsCompleted && !_loopCompleted.Task.IsCompleted)
        {
            // The deadline won. No further database work is attempted:
            // the outcome — if there is one — is left for the next start's
            // reconciliation.
            _logger.LogWarning(
                "[AiWorker] The shared shutdown deadline expired. The worker is returning; " +
                "any job still in flight is left 'Processing' for the startup reconciliation.");
        }
    }

    // ---------------------------------------------------------------------
    // Startup reconciliation
    // ---------------------------------------------------------------------

    /// <summary>
    /// Fails every job that the previous run of the backend left
    /// processing.
    /// </summary>
    /// <param name="stoppingToken">The host's stopping token.</param>
    /// <remarks>
    /// <b>Safe only under the single-backend-instance constraint.</b> The
    /// predicate has no instance discriminator: with two instances, one
    /// instance's startup would falsely fail the other instance's live
    /// job.
    /// </remarks>
    private async Task ReconcileInterruptedJobsAsync(CancellationToken stoppingToken)
    {
        try
        {
            var affected = await RunScopedAsync(
                (jobService, token) => jobService.ReconcileInterruptedJobsAsync(RetentionWindow(), token),
                stoppingToken).ConfigureAwait(false);
            _logger.LogInformation(
                "[AiWorker] Startup reconciliation completed. InterruptedJobsFailed={Count}",
                affected);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A failed reconciliation must not stop the worker from
            // starting: the interrupted rows are still visible to the next
            // reconciliation, and a job that is still queued is still
            // claimable.
            _logger.LogError(ex, "[AiWorker] The startup reconciliation failed.");
        }
    }

    // ---------------------------------------------------------------------
    // The claim-and-process cycle
    // ---------------------------------------------------------------------

    /// <summary>
    /// Claims one job and processes it to its outcome.
    /// </summary>
    /// <param name="stoppingToken">The host's stopping token.</param>
    /// <returns>
    /// True when a job was claimed and its outcome was handled; false when
    /// nothing was claimable.
    /// </returns>
    private async Task<bool> TryClaimAndProcessAsync(CancellationToken stoppingToken)
    {
        // ── a. Claim — a short scope, a short transaction ─────────────
        AiGenerationJobWorkItem? claim;

        try
        {
            claim = await RunScopedAsync(
                (jobService, token) => jobService.ClaimNextJobAsync(token),
                stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[AiWorker] The claim failed.");
            return false;
        }

        if (claim is null)
        {
            // Nothing eligible.
            return false;
        }

        // ── The claim→generation gate ────────────────────────────────
        //
        // The M1 signal can arrive while a claim is in flight, and the
        // claim may commit afterwards. The shutdown state is therefore
        // re-checked under the lock AFTER the claim returns and BEFORE
        // the upstream call begins.
        CancellationTokenSource? drainCts = null;
        CancellationToken drainToken = default;

        lock (_gate)
        {
            if (_shutdownAccepted)
            {
                // M1 fired while the claim was in flight. If the claim
                // committed, the row is now 'Processing'. No upstream
                // generation is started, and no database write is
                // attempted: the shutdown budget may already be gone. The
                // row stays 'Processing', and the EXISTING startup
                // reconciliation resolves it as Failed /
                // interrupted_by_restart. No new state is invented.
            }
            else
            {
                // The previous generation's drain CTS is retired here.
                // It is NOT disposed immediately: its cancellation observer
                // may still be running, and the disposal predicate is
                // evaluated for the retired CTSs separately.
                if (_drainCts is not null)
                {
                    _retiredDrainCts.Add(_drainCts);
                }

                // The drain CTS is published here. It carries NO timer of
                // its own: the budget is enforced by the worker-owned
                // timer.
                //
                // The ownership counter is NOT reset here. It changes only
                // through the documented ownership lifecycle — an
                // increment under the lock before the lock is released,
                // and a decrement in a finally on every path.
                drainCts = new CancellationTokenSource();
                _drainCts = drainCts;
                _drainPhase = DrainPhase.Active;
                drainToken = drainCts.Token;
            }
        }

        if (drainCts is null)
        {
            // The shutdown was accepted after the claim committed. The
            // slot is released by process exit, and the row is left for
            // the startup reconciliation.
            _logger.LogInformation(
                "[AiWorker] Job {JobId} was claimed as the shutdown began. It is left 'Processing' for the startup reconciliation.",
                claim.JobId);
            return true;
        }

        try
        {
            await ProcessClaimedJobAsync(claim, drainToken).ConfigureAwait(false);
        }
        finally
        {
            // The drain CTS's lifetime ends with the generation. The
            // disposal itself is governed by the disposal predicate, so
            // it is attempted here and again when the loop unwinds.
            CompleteDrainPhase();

            TryDisposeDrainCts();
        }

        return true;
    }

    /// <summary>
    /// Runs the claimed job: the progress write, the upstream call, and
    /// the outcome's persistence.
    /// </summary>
    /// <param name="claim">The claimed job.</param>
    /// <param name="drainToken">
    /// The drain token. It is passed to the upstream call and to nothing
    /// else.
    /// </param>
    /// <remarks>
    /// <b>No scope is held across the upstream call.</b> The scope that
    /// read the job's parameters is disposed before the call begins.
    /// <para>
    /// <b>The upstream call observes the user's cancellation.</b> A
    /// separate, linked token carries the user's cancellation into the
    /// HTTP request, so the request is genuinely aborted rather than
    /// merely ignored. The upstream request's outcome is then resolved
    /// through the durable <c>CancelRequested</c> flag, exactly as it
    /// always was — so a cancellation can never be mistaken for a
    /// failure, and a failure can never be mistaken for a cancellation.
    /// </para>
    /// </remarks>
    private async Task ProcessClaimedJobAsync(AiGenerationJobWorkItem claim, CancellationToken drainToken)
    {
        // ── d. Re-check the effective switch (E2) ────────────────────
        //
        // The check is placed AFTER the claim — so the job's terminal
        // state is recorded correctly — and BEFORE the upstream call, so
        // no external request is made. A disable is a PERMANENT failure:
        // retrying cannot fix a configuration.
        if (!_jobOptions.Value.EffectiveJobEnabled)
        {
            _logger.LogInformation(
                "[AiWorker] Job {JobId} fails closed: the AI feature is disabled.",
                claim.JobId);

            await PersistFailureAsync(
                claim,
                AiGenerationJobErrorCodes.FeatureDisabled,
                AiErrorMessages.FeatureDisabled).ConfigureAwait(false);

            return;
        }

        // ── Persist the honest progress message ──────────────────────
        //
        // The stage is NOT changed here: it stays 'FetchingData' for the
        // whole upstream request, because the stage describes the
        // backend's own activity and the backend holds the entire
        // upstream request in that one stage.
        await UpdateProgressAsync(
                claim.JobId,
                UpstreamRequestProgressMessage,
                claim.OwnerId,
                claim.Stage,
                claim.AttemptCount)
            .ConfigureAwait(false);

        // ── e. The upstream call — NO scope is held ───────────────────
        var request = new AdminAiGenerateDescriptionRequest
        {
            // The job's PERSISTED name and Steam App ID are the
            // authoritative inputs. A ProductId that became NULL because
            // the product was deleted does not abort the generation.
            ProductName = claim.ProductName,
            SteamAppId = claim.SteamAppId,
        };

        AiDescriptionTranslationResponse? response = null;
        AiUpstreamFailure? failure = null;
        var drainAborted = false;
        var userCancelled = false;

        // ── The user's cancellation ───────────────────────────────────
        //
        // The durable `CancelRequested` flag is the ONLY channel through
        // which the HTTP cancel endpoint can reach a worker that is
        // already inside the upstream call: the endpoint and the worker
        // are different processes' worth of state, and there is no
        // in-process signalling path between them.
        //
        // So the worker watches the flag while the request is in flight,
        // and translates a `true` into a cancellation of the HTTP
        // request's own token. That aborts the request on the wire, which
        // is what makes the cancellation END-TO-END: the Python service
        // sees the disconnect, and it stops the Ollama generation.
        using var userCancelCts = new CancellationTokenSource();
        using var upstreamCts = CancellationTokenSource.CreateLinkedTokenSource(
            drainToken,
            userCancelCts.Token);

        using var watcherStop = new CancellationTokenSource();
        var watcher = WatchForUserCancellationAsync(
            claim.JobId,
            userCancelCts,
            watcherStop.Token);

        try
        {
            response = await _generator
                .GenerateDescriptionAsync(request, upstreamCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (userCancelCts.IsCancellationRequested)
        {
            // The Admin cancelled the job while the upstream request was
            // in flight. The request was aborted on the wire.
            //
            // This is NOT a failure and NOT a retryable upstream error:
            // the job becomes terminal 'Cancelled' below, and no result
            // is persisted.
            userCancelled = true;

            _logger.LogInformation(
                "[AiWorker] The upstream request for job {JobId} was aborted because the job was cancelled.",
                claim.JobId);
        }
        catch (OperationCanceledException) when (drainToken.IsCancellationRequested)
        {
            // The drain budget expired, or the shared host deadline
            // cancelled the drain.
            //
            // This is SHUTDOWN, not a user cancellation and not a
            // retryable upstream failure. The job is deliberately left
            // 'Processing': the next start's reconciliation resolves it
            // as Failed / interrupted_by_restart.
            drainAborted = true;

            _logger.LogWarning(
                "[AiWorker] The drain budget for job {JobId} expired. The job is left 'Processing' for the startup reconciliation.",
                claim.JobId);
        }
        catch (ApiException ex)
        {
            // A controlled upstream failure. The classification rides on
            // the exception; when it is absent, the status is used as the
            // discriminator.
            failure = ex.ErrorCode is null
                ? _generator.ClassifyFailure(ex.StatusCode, envelopeCode: null)
                : new AiUpstreamFailure(
                    ex.StatusCode,
                    ex.Message,
                    ex.ErrorCode,
                    ex.IsRetryable ?? false);
        }
        catch (Exception ex)
        {
            // An unexpected failure. It is classified as a transient
            // upstream failure: the transport-level classification is the
            // conservative one, because an unexpected exception says
            // nothing about the upstream's state.
            _logger.LogError(ex, "[AiWorker] The upstream call for job {JobId} failed unexpectedly.", claim.JobId);

            failure = _generator.ClassifyFailure(502, envelopeCode: null);
        }
        finally
        {
            // The watcher is stopped before the outcome is persisted, so
            // no database scope is created while it is still polling.
            watcherStop.Cancel();

            try
            {
                await watcher.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[AiWorker] The cancellation watcher for job {JobId} did not stop cleanly.", claim.JobId);
            }
        }

        // ── f. Persist the outcome — a SHORT scope ────────────────────
        if (drainAborted)
        {
            // Nothing is persisted. The row stays exactly as it was.
            return;
        }

        if (userCancelled)
        {
            // The job becomes terminal 'Cancelled'. The write is
            // conditional on the job still being 'Processing', and the
            // durable flag is re-read first, so a cancellation that
            // raced a successful response still resolves as a
            // cancellation rather than as a completion.
            await AcknowledgeCancellationAsync(
                claim.JobId,
                claim.OwnerId,
                claim.Stage,
                claim.AttemptCount,
                claim.ProgressMessage).ConfigureAwait(false);

            return;
        }

        if (failure is not null)
        {
            await PersistUpstreamFailureAsync(claim, failure.Value).ConfigureAwait(false);
            return;
        }

        await PersistSuccessAsync(claim, response!).ConfigureAwait(false);
    }

    /// <summary>
    /// Watches the durable <c>CancelRequested</c> flag of a running job and
    /// cancels the upstream request when it is set.
    /// </summary>
    /// <param name="jobId">The watched job's identifier.</param>
    /// <param name="userCancelCts">
    /// The CTS that is cancelled when the flag is observed. Its token is
    /// linked into the upstream request's token.
    /// </param>
    /// <param name="stopToken">
    /// A token that ends the watch when the upstream call has returned.
    /// </param>
    /// <remarks>
    /// <para>
    /// <b>This is a poll, not a subscription.</b> The cancel endpoint
    /// writes a durable flag; there is no push channel between the HTTP
    /// request and the worker, and adding one would mean a second,
    /// unsynchronised source of truth. The poll interval is short enough
    /// for the cancellation to take effect promptly.
    /// </para>
    /// <para>
    /// <b>A failed read is not a cancellation.</b> A transient database
    /// error must never be mistaken for "the Admin cancelled the job":
    /// the watch simply tries again.
    /// </para>
    /// </remarks>
    private async Task WatchForUserCancellationAsync(
        Guid jobId,
        CancellationTokenSource userCancelCts,
        CancellationToken stopToken)
    {
        while (!stopToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(
                    UserCancellationPollIntervalMilliseconds,
                    stopToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The watch was stopped normally.
                return;
            }

            if (userCancelCts.IsCancellationRequested)
            {
                // The upstream request has already been aborted.
                return;
            }

            var current = await LoadForPersistenceAsync(jobId).ConfigureAwait(false);

            if (current is null)
            {
                // The row is gone. There is nothing to cancel, and the
                // persistence path will discard the result anyway.
                return;
            }

            if (!current.CancelRequested)
            {
                continue;
            }

            _logger.LogInformation(
                "[AiWorker] Job {JobId} was cancelled by the Admin. The upstream request is being aborted.",
                jobId);

            // The linked upstream token observes this immediately, so the
            // HTTP request is aborted on the wire.
            userCancelCts.Cancel();

            return;
        }
    }

    // ---------------------------------------------------------------------
    // The notification path
    // ---------------------------------------------------------------------

    /// <summary>
    /// Publishes a minimal, metadata-only notification to the owning
    /// Admin's group.
    /// </summary>
    /// <param name="ownerId">The owning Admin's user id.</param>
    /// <param name="notification">The payload.</param>
    /// <remarks>
    /// <para>
    /// <b>It is called only after the write has succeeded.</b> Every
    /// caller checks the write's outcome first: a failed or zero-row
    /// conditional write produces no notification at all.
    /// </para>
    /// <para>
    /// <b>It never holds a database scope.</b> The caller's scope has
    /// already been disposed by the time this runs — the notification is
    /// an external I/O, and a pooled connection must not be held across
    /// it.
    /// </para>
    /// <para>
    /// <b>A failed notification changes nothing.</b> The job state is
    /// already persisted; a delivery failure is logged as metadata only
    /// and swallowed. REST remains the recovery path, so the client's
    /// next fetch sees the truth regardless.
    /// </para>
    /// </remarks>
    private async Task NotifyJobChangedAsync(
        Guid ownerId,
        AiGenerationJobNotification notification)
    {
        try
        {
            // No cancellation token: the notification must not be abandoned
            // because the worker's drain token was cancelled. The job
            // state is already persisted, and the notification is only a
            // hint about it.
            await _notifier
                .NotifyJobChangedAsync(ownerId, notification, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The persisted job state is NOT undone and NOT
            // misrepresented by a failed delivery.
            _logger.LogWarning(
                ex,
                "[AiWorker] The notification for job {JobId} could not be delivered. The persisted job state is unchanged; REST remains the recovery path.",
                notification.JobId);
        }
    }

    /// <summary>
    /// Builds the minimal payload for a persisted state change.
    /// </summary>
    /// <param name="jobId">The job's identifier.</param>
    /// <param name="status">The persisted status.</param>
    /// <param name="stage">The persisted stage.</param>
    /// <param name="attemptCount">The persisted attempt count.</param>
    /// <param name="progressMessage">The persisted progress message.</param>
    /// <param name="completedAt">The persisted completion time, if the job is terminal.</param>
    /// <param name="errorCode">The stable error code, if the job failed.</param>
    /// <returns>The payload.</returns>
    /// <remarks>
    /// The payload carries metadata only. It never carries the translated
    /// text, the edited draft, the evidence excerpts, the persisted
    /// <c>Result</c> JSON, the Steam payload, a raw provider response, a
    /// Python error body, a token, a credential, a connection detail, an
    /// exception message or a stack trace.
    /// </remarks>
    private static AiGenerationJobNotification BuildNotification(
        Guid jobId,
        string status,
        string? stage,
        int attemptCount,
        string? progressMessage,
        DateTime? completedAt,
        string? errorCode) => new()
        {
            JobId = jobId,
            Status = status,
            Stage = stage,
            AttemptCount = attemptCount,
            ProgressMessage = progressMessage,
            UpdatedAt = DateTime.UtcNow,
            CompletedAt = completedAt,
            ErrorCode = errorCode,
        };

    // ---------------------------------------------------------------------
    // The outcome's persistence
    // ---------------------------------------------------------------------

    /// <summary>
    /// Persists a successful generation.
    /// </summary>
    /// <param name="claim">The claimed job.</param>
    /// <param name="response">The upstream's translation response.</param>
    /// <remarks>
    /// <b>All result persistence is a conditional write.</b> The write
    /// requires the expected <c>Processing</c> state; a zero-row outcome
    /// means the job was deleted, cancelled, or otherwise moved, and the
    /// result is discarded. The worker never re-inserts a job and never
    /// issues an unconditional write.
    /// <para>
    /// <b>The product name is stamped into the draft.</b> The upstream's
    /// answer carries the translated description and the deterministic
    /// Steam facts, but no product name — so without this the persisted
    /// draft would not know which game it describes. Writing the name
    /// into the draft makes the name and the description one indivisible
    /// snapshot: they always describe the same game, and they survive a
    /// refresh, a navigation, or a logout and a later login, because they
    /// are persisted together.
    /// </para>
    /// </remarks>
    private async Task PersistSuccessAsync(
        AiGenerationJobWorkItem claim,
        AiDescriptionTranslationResponse response)
    {
        string payload;

        try
        {
            // The name is stamped **before** the serialisation, so it
            // travels inside the draft's own payload. A draft persisted
            // before this field existed simply carries no name, and it
            // still restores — no name is invented for it.
            response.ProductName = ResolveDraftProductName(claim, response);

            payload = JsonSerializer.Serialize(response, ResultJsonOptions);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[AiWorker] The result for job {JobId} could not be serialised.", claim.JobId);

            await PersistFailureAsync(
                claim,
                AiGenerationJobErrorCodes.UpstreamInvalidResponse,
                AiErrorMessages.UpstreamInvalid).ConfigureAwait(false);

            return;
        }

        // ── Re-read the job ──────────────────────────────────────────
        //
        // The durable CancelRequested flag is the source of truth for a
        // user-requested cancellation. The row may also have been
        // deleted, or moved by somebody else.
        var current = await LoadForPersistenceAsync(claim.JobId).ConfigureAwait(false);

        if (current is null)
        {
            // The row is gone — its owner was deleted, and the cascade
            // removed it. The result is discarded.
            _logger.LogInformation(
                "[AiWorker] The result for job {JobId} was discarded: the row no longer exists.",
                claim.JobId);
            return;
        }

        if (current.CancelRequested)
        {
            // A cancellation was requested. The generated result is
            // DISCARDED: it is not persisted as a draft or a result, and
            // 'Completed' is not written. The job becomes terminal
            // 'Cancelled' — and only then is the global slot released.
            await AcknowledgeCancellationAsync(
                claim.JobId,
                claim.OwnerId,
                claim.Stage,
                claim.AttemptCount,
                claim.ProgressMessage).ConfigureAwait(false);
            return;
        }

        var written = await RunPersistenceAsync((jobService, token) =>
            jobService.CompleteAsync(
                claim.JobId,
                payload,
                AiGenerationJobStages.FetchingData,
                RetentionWindow(),
                token)).ConfigureAwait(false);

        if (written)
        {
            _logger.LogInformation("[AiWorker] Job {JobId} completed.", claim.JobId);

            // The result is persisted. Only now is the completion
            // announced — and the announcement carries metadata only,
            // never the result itself.
            await NotifyJobChangedAsync(
                claim.OwnerId,
                BuildNotification(
                    claim.JobId,
                    AiGenerationJobStatuses.Completed,
                    AiGenerationJobStages.FetchingData,
                    claim.AttemptCount,
                    current.ProgressMessage,
                    completedAt: DateTime.UtcNow,
                    errorCode: null)).ConfigureAwait(false);

            return;
        }

        // Zero rows: the job was deleted, cancelled, or already terminal.
        // This is the normal late-result guard, not a failure. A
        // cancellation that raced the write is resolved here, so the job
        // never stays 'Processing' with a result that was refused.
        await ResolveRefusedWriteAsync(claim.JobId).ConfigureAwait(false);
    }

    /// <summary>
    /// Resolve the product name to store inside the successful draft.
    /// </summary>
    /// <param name="claim">The claimed job.</param>
    /// <param name="response">The upstream's translation response.</param>
    /// <returns>
    /// The draft's product name, or <c>null</c> when no name can be
    /// established.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The name must be the **Steam title of the asserted App ID** —
    /// the exact title the administrator selected — because it is what
    /// "Apply to Form" writes into the product's name field.
    /// </para>
    /// <para>
    /// The job's own persisted <c>ProductName</c> is not always that
    /// title. For a <c>Create</c> job it is: the client sent the
    /// selected title and the backend stored it. For an <c>Edit</c> job
    /// the backend deliberately stores the **product row's** name
    /// instead, because the product row is the authoritative record for
    /// an edit — and that name is the shop's own name, not a Steam
    /// title. Writing it into the draft would put the shop's name on a
    /// draft that describes a Steam game.
    /// </para>
    /// <para>
    /// The authoritative Steam title is recovered from the upstream's own
    /// **evidence**: the retrieval records the title Steam reported for
    /// the App ID under the field path <c>name</c>, and the upstream's
    /// identity check has already proved that this title is the game the
    /// generation was requested for. It is therefore the very title the
    /// administrator selected.
    /// </para>
    /// <para>
    /// When no name can be established, <c>null</c> is returned and the
    /// draft simply carries no name. That is the legacy shape, and it
    /// restores safely — a name is never invented.
    /// </para>
    /// </remarks>
    private static string? ResolveDraftProductName(
        AiGenerationJobWorkItem claim,
        AiDescriptionTranslationResponse response)
    {
        // The Steam title, as the upstream reported it for this App ID.
        var steamTitle = ReadSteamTitleFromEvidence(response);

        if (!string.IsNullOrWhiteSpace(steamTitle))
        {
            return steamTitle;
        }

        // The upstream carried no title evidence. The job's own persisted
        // name is the next best answer, and it is correct for a `Create`
        // job — where the client sent the selected title. For an `Edit`
        // job it is the product row's name, which is not a Steam title,
        // so it is deliberately **not** used there: writing the shop's
        // own name into a Steam draft would rename the product on apply.
        if (string.Equals(
                claim.OperationType,
                AiGenerationJobOperationTypes.Create,
                StringComparison.Ordinal))
        {
            var name = claim.ProductName?.Trim();

            return string.IsNullOrWhiteSpace(name) ? null : name;
        }

        return null;
    }

    /// <summary>
    /// Read Steam's own title for the retrieved App ID out of the
    /// upstream's evidence.
    /// </summary>
    /// <param name="response">The upstream's translation response.</param>
    /// <returns>The title, or <c>null</c> when the evidence carries none.</returns>
    /// <remarks>
    /// The evidence entry for the field path <c>name</c> holds the title
    /// exactly as Steam reported it, bounded by the upstream's own value
    /// limit. A **truncated** entry is not used: a cut-off title would
    /// be a different string from the title the administrator selected,
    /// and applying it would rename the product to something that does
    /// not exist.
    /// </remarks>
    private static string? ReadSteamTitleFromEvidence(AiDescriptionTranslationResponse response)
    {
        var evidence = response?.Evidence;

        if (evidence is null || evidence.Count == 0)
        {
            return null;
        }

        foreach (var entry in evidence)
        {
            if (!string.Equals(entry?.FieldPath, "name", StringComparison.Ordinal))
            {
                continue;
            }

            if (entry!.Truncated)
            {
                return null;
            }

            var excerpt = entry.Excerpt?.Trim();

            return string.IsNullOrWhiteSpace(excerpt) ? null : excerpt;
        }

        return null;
    }

    /// <summary>
    /// Persists an upstream failure, deciding between a backoff and a
    /// terminal failure.
    /// </summary>
    /// <param name="claim">The claimed job.</param>
    /// <param name="failure">The classified failure.</param>
    /// <remarks>
    /// <b>The backoff is persisted, not slept.</b> A retryable failure
    /// with attempts remaining returns the job to <c>Queued</c> with a
    /// <c>NextAttemptAt</c>, and the worker releases the slot and
    /// continues its loop immediately. The delay is enforced by the claim
    /// query, not by a sleep — so one flaky provider cannot stall every
    /// other Admin's job.
    /// </remarks>
    private async Task PersistUpstreamFailureAsync(
        AiGenerationJobWorkItem claim,
        AiUpstreamFailure failure)
    {
        var maxAttempts = _jobOptions.Value.EffectiveMaxAttempts;

        // A cancellation was requested while the upstream call was in
        // flight: the failure is discarded and the job becomes terminal
        // 'Cancelled'.
        var current = await LoadForPersistenceAsync(claim.JobId).ConfigureAwait(false);

        if (current is null)
        {
            _logger.LogInformation(
                "[AiWorker] The failure for job {JobId} was discarded: the row no longer exists.",
                claim.JobId);
            return;
        }

        if (current.CancelRequested)
        {
            await AcknowledgeCancellationAsync(
                claim.JobId,
                claim.OwnerId,
                claim.Stage,
                claim.AttemptCount,
                current.ProgressMessage).ConfigureAwait(false);
            return;
        }

        var attemptCount = current.AttemptCount;

        var retryable = failure.IsRetryable;
        var attemptsRemain = attemptCount < maxAttempts;

        if (retryable && attemptsRemain)
        {
            var delay = ComputeBackoffDelay(attemptCount, _jobOptions.Value);
            var nextAttemptAt = DateTime.UtcNow.Add(delay);

            var written = await RunPersistenceAsync((jobService, token) =>
                jobService.ScheduleRetryAsync(
                    claim.JobId,
                    nextAttemptAt,
                    failure.ErrorCode,
                    failure.Message,
                    AiGenerationJobStages.FetchingData,
                    token)).ConfigureAwait(false);

            _logger.LogInformation(
                "[AiWorker] Job {JobId} failed transiently (code={Code}). It is back in the queue; the next attempt is at {NextAttemptAt}. Attempts={Attempts}/{MaxAttempts}.",
                claim.JobId,
                failure.ErrorCode,
                nextAttemptAt,
                attemptCount,
                maxAttempts);

            if (!written)
            {
                // The row had already moved on. Nothing was persisted, so
                // nothing is announced.
                await ResolveRefusedWriteAsync(claim.JobId).ConfigureAwait(false);
                return;
            }

            // The backoff is persisted. The job is back in the queue, and
            // the notification says exactly that — the error code is the
            // stable, machine-readable one, never the upstream's message.
            await NotifyJobChangedAsync(
                claim.OwnerId,
                BuildNotification(
                    claim.JobId,
                    AiGenerationJobStatuses.Queued,
                    AiGenerationJobStages.FetchingData,
                    attemptCount,
                    current.ProgressMessage,
                    completedAt: null,
                    errorCode: failure.ErrorCode)).ConfigureAwait(false);

            return;
        }

        // Permanent, or the attempts are exhausted.
        var errorCode = retryable
            ? AiGenerationJobErrorCodes.MaxAttemptsExhausted
            : failure.ErrorCode;

        var errorMessage = retryable
            ? AiErrorMessages.UpstreamUnavailable
            : failure.Message;

        await PersistFailureAsync(claim, errorCode, errorMessage, current.ProgressMessage).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes a terminal failure.
    /// </summary>
    /// <param name="claim">The claimed job.</param>
    /// <param name="errorCode">The stable, machine-readable error code.</param>
    /// <param name="errorMessage">The sanitised, Admin-facing message.</param>
    /// <param name="progressMessage">The job's progress message.</param>
    /// <remarks>
    /// The notification follows the write, and carries the stable error
    /// code — never the Admin-facing message, which may carry detail the
    /// payload contract excludes.
    /// </remarks>
    private async Task PersistFailureAsync(
        AiGenerationJobWorkItem claim,
        string errorCode,
        string errorMessage,
        string? progressMessage = null)
    {
        var written = await RunPersistenceAsync((jobService, token) =>
            jobService.FailAsync(
                claim.JobId,
                errorCode,
                errorMessage,
                AiGenerationJobStages.FetchingData,
                RetentionWindow(),
                token)).ConfigureAwait(false);

        if (!written)
        {
            // The row had already moved on. Nothing was persisted, so
            // nothing is announced.
            await ResolveRefusedWriteAsync(claim.JobId).ConfigureAwait(false);
            return;
        }

        await NotifyJobChangedAsync(
            claim.OwnerId,
            BuildNotification(
                claim.JobId,
                AiGenerationJobStatuses.Failed,
                AiGenerationJobStages.FetchingData,
                claim.AttemptCount,
                progressMessage ?? claim.ProgressMessage,
                completedAt: DateTime.UtcNow,
                errorCode: errorCode)).ConfigureAwait(false);
    }

    /// <summary>
    /// Transitions a cancel-requested job to the terminal
    /// <c>Cancelled</c> state.
    /// </summary>
    /// <param name="jobId">The job's identifier.</param>
    /// <param name="ownerId">The owning Admin's user id.</param>
    /// <param name="stage">The job's stage.</param>
    /// <param name="attemptCount">The job's attempt count.</param>
    /// <param name="progressMessage">The job's progress message.</param>
    /// <remarks>
    /// <para>
    /// <b>The global slot is released only after this write has
    /// completed.</b> The write is conditional on the job still being
    /// <c>Processing</c>, so a row that was moved in the meantime is
    /// simply left alone.
    /// </para>
    /// <para>
    /// <b>The cancellation is announced only after it is
    /// persisted.</b> A cancellation that was merely requested — the
    /// durable flag — is never announced as a terminal state.
    /// </para>
    /// </remarks>
    private async Task AcknowledgeCancellationAsync(
        Guid jobId,
        Guid ownerId,
        string? stage,
        int attemptCount,
        string? progressMessage)
    {
        var written = await RunPersistenceAsync((jobService, token) =>
            jobService.AcknowledgeCancellationAsync(jobId, RetentionWindow(), token))
            .ConfigureAwait(false);

        if (!written)
        {
            _logger.LogInformation(
                "[AiWorker] The cancellation for job {JobId} was discarded (rowsAffected=0). The row was deleted, cancelled, or already terminal.",
                jobId);
            return;
        }

        _logger.LogInformation("[AiWorker] Job {JobId} was cancelled.", jobId);

        await NotifyJobChangedAsync(
            ownerId,
            BuildNotification(
                jobId,
                AiGenerationJobStatuses.Cancelled,
                stage,
                attemptCount,
                progressMessage,
                completedAt: DateTime.UtcNow,
                errorCode: null)).ConfigureAwait(false);
    }

    /// <summary>
    /// Resolves a write that the conditional predicate refused.
    /// </summary>
    /// <param name="jobId">The job's identifier.</param>
    /// <remarks>
    /// A refused write means the row was deleted, cancelled, or already
    /// terminal. The one case the worker must still resolve is a
    /// cancellation that raced the write: the job would otherwise stay
    /// <c>Processing</c> with a cancellation request on it. The
    /// acknowledgement write is itself conditional, so it can only ever
    /// move a still-processing row.
    /// </remarks>
    private async Task ResolveRefusedWriteAsync(Guid jobId)
    {
        var current = await LoadForPersistenceAsync(jobId).ConfigureAwait(false);

        if (current is null)
        {
            _logger.LogInformation(
                "[AiWorker] The write for job {JobId} was discarded: the row no longer exists.",
                jobId);
            return;
        }

        if (current.CancelRequested)
        {
            await AcknowledgeCancellationAsync(
                jobId,
                current.OwnerId,
                current.Stage,
                current.AttemptCount,
                current.ProgressMessage).ConfigureAwait(false);
            return;
        }

        _logger.LogInformation(
            "[AiWorker] The write for job {JobId} was discarded: the row was deleted or already terminal.",
            jobId);
    }

    /// <summary>
    /// Writes the honest progress message.
    /// </summary>
    /// <param name="jobId">The job's identifier.</param>
    /// <param name="message">The progress message.</param>
    /// <param name="ownerId">The owning Admin's user id.</param>
    /// <param name="stage">The job's stage.</param>
    /// <param name="attemptCount">The job's attempt count.</param>
    /// <remarks>
    /// <para>
    /// A progress write is best-effort. It is not part of the outcome, so
    /// its failure does not change the job's fate.
    /// </para>
    /// <para>
    /// <b>The notification follows the write.</b> It is published only
    /// when the write actually reached the row: the service's own row
    /// count decides it, so a zero-row write — the job already moved on —
    /// produces no notification.
    /// </para>
    /// </remarks>
    private async Task UpdateProgressAsync(
        Guid jobId,
        string message,
        Guid ownerId,
        string? stage,
        int attemptCount)
    {
        var written = false;

        try
        {
            written = await RunPersistenceAsync((jobService, token) =>
                jobService.UpdateProgressAsync(jobId, message, token)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[AiWorker] The progress write for job {JobId} failed.", jobId);
            return;
        }

        if (!written)
        {
            // The job had already moved on. Nothing was persisted, so
            // nothing is announced.
            return;
        }

        await NotifyJobChangedAsync(
            ownerId,
            BuildNotification(
                jobId,
                AiGenerationJobStatuses.Processing,
                stage,
                attemptCount,
                message,
                completedAt: null,
                errorCode: null)).ConfigureAwait(false);
    }

    /// <summary>
    /// Re-reads a job for the persistence decision.
    /// </summary>
    /// <param name="jobId">The job's identifier.</param>
    /// <returns>The job, or <c>null</c> when the row no longer exists.</returns>
    /// <remarks>
    /// This read is <b>not</b> a write, so it does not need the
    /// deadline-linked budget — but it still creates a scope, and scope
    /// creation is gated by the same admission protocol, so a read never
    /// reaches a provider that is being disposed.
    /// </remarks>
    private async Task<AiGenerationJobWorkItem?> LoadForPersistenceAsync(Guid jobId)
    {
        try
        {
            return await RunScopedAsync(
                (jobService, _) => jobService.GetJobForWorkerAsync(jobId)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[AiWorker] The re-read of job {JobId} failed.", jobId);
            return null;
        }
    }

    // ---------------------------------------------------------------------
    // The race-safe admission protocol
    // ---------------------------------------------------------------------

    /// <summary>
    /// Runs a database operation under the race-safe admission protocol.
    /// </summary>
    /// <typeparam name="T">The operation's result type.</typeparam>
    /// <param name="operation">The operation, given the job service and a
    /// bounded token.</param>
    /// <returns>The operation's result.</returns>
    /// <remarks>
    /// <para>
    /// <b>The admission decision and the host-deadline acceptance are
    /// ordered through the same lock.</b> A volatile Boolean check
    /// followed by scope creation would not be enough: the deadline could
    /// be accepted in between the check and the scope's creation, and the
    /// write would then run against a provider that is being disposed.
    /// Here, the admission is taken under <c>_gate</c> and the deadline's
    /// acceptance is taken under the <b>same</b> lock, so the two
    /// decisions have a total order.
    /// </para>
    /// <para>
    /// <b>The write is bounded twice.</b> By its own finite per-write
    /// budget <c>P</c>, and by the shared host deadline, which is linked
    /// into the write's token. The drain CTS is <b>not</b> part of it:
    /// aborting the upstream never cancels a write, and a write never
    /// aborts the upstream.
    /// </para>
    /// <para>
    /// <b>A write that fails leaves the job alone.</b> The row stays
    /// <c>Processing</c>, and the next start's reconciliation resolves it.
    /// The worker never claims a successful persistence on the strength
    /// of a cancellation — only on a completed write with the expected row
    /// count.
    /// </para>
    /// </remarks>
    private async Task<bool> RunPersistenceAsync(
        Func<IAiGenerationJobService, CancellationToken, Task<bool>> operation)
    {
        // ── The admission decision — under the lock ──────────────────
        //
        // After the host deadline has been accepted, no new database
        // operation may be admitted and no new scope may be created.
        lock (_gate)
        {
            if (_hostDeadlineAccepted)
            {
                _logger.LogWarning(
                    "[AiWorker] A database operation was not admitted: the host deadline had already been accepted.");
                return false;
            }

            _admittedOperations++;
        }

        try
        {
            // The scope is created AFTER the admission, and it is disposed
            // before this method returns — so no scope outlives the write.
            using var scope = _scopeFactory.CreateScope();
            var jobService = scope.ServiceProvider.GetRequiredService<IAiGenerationJobService>();

            using var budgetCts = new CancellationTokenSource(
                TimeSpan.FromSeconds(PersistenceBudgetSeconds));

            using var persistCts = CancellationTokenSource.CreateLinkedTokenSource(
                budgetCts.Token,
                _hostDeadlineToken);

            return await operation(jobService, persistCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The per-write budget elapsed, or the shared host deadline
            // fired. The row is left EXACTLY as it was: still
            // 'Processing'. The next start's reconciliation resolves it.
            _logger.LogWarning(
                "[AiWorker] A database operation was cancelled. The row is left 'Processing' for the startup reconciliation.");
            return false;
        }
        catch (ObjectDisposedException ex)
        {
            // The root provider was disposed while this operation was in
            // flight. The row is left 'Processing'.
            _logger.LogWarning(ex,
                "[AiWorker] A database operation failed because the provider was disposed. The row is left 'Processing' for the startup reconciliation.");
            return false;
        }
        catch (Exception ex)
        {
            // The operation failed. The row is left 'Processing', and the
            // next start's reconciliation resolves it.
            _logger.LogError(ex,
                "[AiWorker] A database operation failed. The row is left 'Processing' for the startup reconciliation.");
            return false;
        }
        finally
        {
            // The admission is released on EVERY path, including the
            // scope-creation failure.
            lock (_gate)
            {
                _admittedOperations--;
            }
        }
    }

    /// <summary>
    /// Runs a read-only database operation under the same admission
    /// protocol.
    /// </summary>
    /// <typeparam name="T">The operation's result type.</typeparam>
    /// <param name="operation">The operation, given the job service.</param>
    /// <returns>The operation's result.</returns>
    private async Task<T> RunScopedAsync<T>(
        Func<IAiGenerationJobService, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_hostDeadlineAccepted)
            {
                _logger.LogWarning(
                    "[AiWorker] A database read was not admitted: the host deadline had already been accepted.");
                return default!;
            }

            _admittedOperations++;
        }

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var jobService = scope.ServiceProvider.GetRequiredService<IAiGenerationJobService>();

            return await operation(jobService, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _admittedOperations--;
            }
        }
    }

    // ---------------------------------------------------------------------
    // The drain lifecycle
    // ---------------------------------------------------------------------

    /// <summary>
    /// The M1 callback: the shutdown-signal handler.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It is invoked <b>synchronously</b> by
    /// <c>ApplicationLifetime.StopApplication()</c>, while that method
    /// holds its own lock, and on Unix it runs on the POSIX signal
    /// thread. It is therefore short, non-blocking, never awaits, and
    /// performs no CTS operation while <c>_gate</c> is held.
    /// </para>
    /// <para>
    /// <b>The monotonic origin is captured on the first line.</b>
    /// <see cref="Stopwatch.GetTimestamp"/> is used, never the wall
    /// clock, which can jump.
    /// </para>
    /// </remarks>
    private void OnApplicationStopping()
    {
        // ── FIRST LINE: the monotonic origin of the shutdown event ────
        long origin = Stopwatch.GetTimestamp();

        TimeSpan? armHostDeadlineFor = null;
        TimeSpan? armDrainTimerFor = null;
        bool hostDeadlineExpired = false;
        bool requestDrainCancel = false;

        // ══ 1. DECIDE — under the lock ═════════════════════════════════
        lock (_gate)
        {
            if (_shutdownAccepted)
            {
                // Idempotent: a second M1 returns immediately.
                return;
            }

            _shutdownAccepted = true;

            // The host's ceiling, represented locally so that the
            // persistence path has a bound even before the shared token
            // becomes observable.
            var hostTimeout = _hostOptions.Value.ShutdownTimeout;

            if (hostTimeout != Timeout.InfiniteTimeSpan)
            {
                var localCeiling = hostTimeout - TimeSpan.FromSeconds(ShutdownCallbackAllowanceSeconds);

                if (localCeiling > TimeSpan.Zero)
                {
                    armHostDeadlineFor = localCeiling;
                }
                else
                {
                    // The host budget is already gone. The deadline is
                    // ACCEPTED here, under the same lock as the admission
                    // decision — so no new database operation can be
                    // admitted after this point.
                    hostDeadlineExpired = true;
                    _hostDeadlineAccepted = true;
                }
            }

            // hostTimeout == Timeout.InfiniteTimeSpan: the host imposes NO
            // ceiling, so the host-deadline CTS is NOT armed. An infinite
            // CancelAfter would be a silent no-op. The worker's own
            // fallback budget and the upstream's finite timeout apply
            // instead.

            // ── The drain's own budget ─────────────────────────────────
            if (_drainPhase == DrainPhase.Active)
            {
                var delay = ComputeDrainDelay(hostTimeout);

                if (delay <= TimeSpan.Zero)
                {
                    requestDrainCancel = true;
                }
                else
                {
                    armDrainTimerFor = delay;
                }
            }
        }

        // ══ 2. ACT — outside the lock ══════════════════════════════════
        //
        // No CTS operation is performed while _gate is held: the global
        // invariant.

        if (armHostDeadlineFor is { } ceiling)
        {
            // CancelAfter only RESCHEDULES the CTS's internal timer; it
            // does not run any cancellation callback on this thread.
            try
            {
                _hostDeadlineCts.CancelAfter(ceiling);
            }
            catch (ObjectDisposedException ex)
            {
                _logger.LogError(ex, "[AiWorker] The host-deadline CTS was disposed while arming.");
            }
            catch (ArgumentOutOfRangeException ex)
            {
                _logger.LogError(ex, "[AiWorker] The host-deadline ceiling {Ceiling} was rejected.", ceiling);
            }
        }

        if (hostDeadlineExpired)
        {
            // Zero or expired budget. CancelAsync() transitions
            // IsCancellationRequested SYNCHRONOUSLY — so the persistence
            // write is signalled at once — and dispatches the callbacks to
            // the pool, so the shutdown-signal thread is never blocked.
            CancelHostDeadlineCts("ApplicationStopping: no host budget remained");
        }

        if (armDrainTimerFor is { } d)
        {
            TryArmDrainTimer(d, "ApplicationStopping");
        }

        if (requestDrainCancel)
        {
            RequestDrainCancellation("ApplicationStopping: no drain budget remained");
        }

        // Wake the claim loop. RunContinuationsAsynchronously means the
        // continuation is never inlined into ApplicationLifetime's lock.
        _shutdownSignal.TrySetResult(true);

        _logger.LogInformation(
            "[AiWorker] The shutdown was accepted. Origin={Origin} AdmittedOperations={Admitted}",
            origin,
            _admittedOperations);
    }

    /// <summary>
    /// The worker timer fired: the drain budget is exhausted.
    /// </summary>
    /// <remarks>
    /// It runs on a thread-pool thread. The timer queue's shared lock is
    /// released before the callback is invoked, so taking <c>_gate</c>
    /// here cannot deadlock against a <c>CancelAfter</c> issued under it.
    /// <para>
    /// <b>This call does not wait for the upstream to complete.</b> It
    /// enters the worker's own cancellation path, which is the whole
    /// point of the worker-owned timer.
    /// </para>
    /// </remarks>
    private void OnDrainTimerExpired()
    {
        RequestDrainCancellation("drain timer expired");
    }

    /// <summary>
    /// The shared host deadline fired.
    /// </summary>
    /// <remarks>
    /// This is the backstop registered in <see cref="StopAsync"/>. It
    /// cancels the drain and records that the deadline expired.
    /// </remarks>
    private void OnSharedDeadline()
    {
        // The deadline is ACCEPTED under the same lock as the admission
        // decision. After this point no new database operation is
        // admitted and no new scope is created.
        lock (_gate)
        {
            _hostDeadlineAccepted = true;
        }

        RequestDrainCancellation("the shared host deadline expired");

        CancelHostDeadlineCts("the shared host deadline expired");

        _deadlineExpired.TrySetResult(true);
    }

    /// <summary>
    /// The single entry point for every cancellation of the drain CTS.
    /// </summary>
    /// <param name="reason">Why the cancellation was requested.</param>
    /// <returns>True when this call initiated the cancellation.</returns>
    /// <remarks>
    /// <para>
    /// <b>It must be synchronous and must never throw.</b> It is invoked
    /// from synchronous framework callbacks — the M1 callback and the
    /// shared-deadline callback — so it cannot be <c>async</c> and cannot
    /// return a task that a caller would have to track.
    /// </para>
    /// <para>
    /// <b>It uses <c>CancelAsync()</c>, not <c>Cancel()</c>.</b>
    /// <c>Cancel()</c> runs the registered callbacks synchronously on the
    /// calling thread; on the M1 path that thread is the POSIX
    /// signal-handling thread. <c>CancelAsync()</c> transitions
    /// <c>IsCancellationRequested</c> synchronously and dispatches the
    /// callbacks to the pool, so the caller returns immediately.
    /// </para>
    /// <para>
    /// <b>The one-shot rule.</b> Exactly one actor may perform the
    /// <c>Active → CancelRequested</c> transition. A second caller sees
    /// <c>CancelRequested</c> and returns <see langword="false"/> without
    /// touching the CTS and without touching the counter.
    /// </para>
    /// </remarks>
    private bool RequestDrainCancellation(string reason)
    {
        CancellationTokenSource cts;

        // ══ DECIDE + acquire ownership — under the lock ════════════════
        lock (_gate)
        {
            if (_drainPhase != DrainPhase.Active)
            {
                // None           → no drain CTS exists
                // CancelRequested → cancellation already requested (one-shot)
                // Completed      → the upstream already returned; nothing to abort
                //
                // NO CTS is touched here, and the counter is NOT touched.
                // This is what makes a late timer callback a safe no-op.
                return false;
            }

            _drainPhase = DrainPhase.CancelRequested;

            // The ownership is acquired BEFORE the lock is released.
            _ctsUsers++;

            // The CTS reference is captured under the lock and used only
            // as a local variable afterwards.
            cts = _drainCts!;
        }

        // ══ EXECUTE — outside the lock ═════════════════════════════════
        //
        // Because the drain CTS carries no timer, this is ALWAYS the
        // first-cancellation path, so the returned task completes only
        // after every registered callback has run.
        Task cancelTask;

        try
        {
            cancelTask = cts.CancelAsync();
        }
        catch (Exception ex)
        {
            // CancelAsync is not documented to throw; if it ever did, the
            // ownership MUST still be released.
            _logger.LogError(ex,
                "[AiWorker] The drain cancellation could not be initiated (reason: {Reason}).",
                reason);

            ReleaseDrainCts();
            _drainCancellationCompleted.TrySetResult(false);
            return false;
        }

        // Fire-and-observe: the observer owns the completion signal and
        // the ownership release. Its exceptions are observed inside it.
        _ = ObserveDrainCancellationAsync(cancelTask, reason);

        return true;
    }

    /// <summary>
    /// Owns the asynchronous half of a cancellation request.
    /// </summary>
    /// <param name="cancelTask">The task returned by
    /// <c>CancelAsync()</c>.</param>
    /// <param name="reason">Why the cancellation was requested.</param>
    /// <remarks>
    /// It observes every exception, records that the callbacks have
    /// completed, and releases the ownership exactly once, on every path.
    /// </remarks>
    private async Task ObserveDrainCancellationAsync(Task cancelTask, string reason)
    {
        try
        {
            await cancelTask.ConfigureAwait(false);

            // Every registered cancellation callback on the drain CTS has
            // now run.
            _drainCancellationCompleted.TrySetResult(true);
        }
        catch (Exception ex)
        {
            // OBSERVED here. Includes ObjectDisposedException, which the
            // ownership protocol makes unreachable — if it ever fires it
            // is a protocol violation worth waking someone for.
            _logger.LogError(ex,
                "[AiWorker] The drain cancellation failed (reason: {Reason}).",
                reason);

            _drainCancellationCompleted.TrySetResult(false);
        }
        finally
        {
            // Exactly once, on every path.
            ReleaseDrainCts();
        }
    }

    /// <summary>
    /// Releases one unit of drain-CTS ownership and retries the disposal.
    /// </summary>
    private void ReleaseDrainCts()
    {
        lock (_gate)
        {
            _ctsUsers--;
        }

        TryDisposeDrainCts();
    }

    /// <summary>
    /// Disposes the retired drain CTSs whose ownership has been released.
    /// </summary>
    /// <remarks>
    /// A retired CTS is disposed only when no operation is in flight
    /// against <b>any</b> drain CTS. The counter is global to the worker,
    /// so a retired CTS can never be disposed while a callback against
    /// another CTS is still running — which is a conservative, sound
    /// condition.
    /// </remarks>
    private void TryDisposeRetiredDrainCts()
    {
        List<CancellationTokenSource> disposable;

        lock (_gate)
        {
            if (_ctsUsers != 0)
            {
                // An operation is still using a CTS.
                return;
            }

            if (_retiredDrainCts.Count == 0)
            {
                return;
            }

            disposable = new List<CancellationTokenSource>(_retiredDrainCts);
            _retiredDrainCts.Clear();
        }

        foreach (var cts in disposable)
        {
            try
            {
                cts.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[AiWorker] Disposing a retired drain CTS failed.");
            }
        }
    }

    /// <summary>
    /// Disposes the drain CTS when the disposal predicate is satisfied.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The predicate is:
    /// </para>
    /// <code>
    /// dispose ⟺  _loopDone == true
    ///          ∧  _ctsUsers == 0
    ///          ∧  _drainCts != null
    /// </code>
    /// <para>
    /// Because every cancellation of the drain CTS passes through
    /// <see cref="RequestDrainCancellation"/> and because the drain CTS
    /// carries no timer of its own, <c>_ctsUsers == 0</c> implies that
    /// every registered cancellation callback has completed. The
    /// disposal is therefore structurally sequenced after the callbacks,
    /// and it does not rely on the framework's tolerance for a
    /// disposal that overlaps a cancellation.
    /// </para>
    /// <para>
    /// The CTS reference is taken UNDER the lock and disposed OUTSIDE it.
    /// </para>
    /// </remarks>
    private void TryDisposeDrainCts()
    {
        CancellationTokenSource? cts = null;

        lock (_gate)
        {
            if (!_loopDone)
            {
                // The upstream may still be unwinding.
                return;
            }

            if (_ctsUsers != 0)
            {
                // An operation is still using the CTS.
                return;
            }

            if (_drainCts is null)
            {
                // Already taken for disposal. The retired CTSs are
                // handled by their own path.
                return;
            }

            cts = _drainCts;
            _drainCts = null;
        }

        try
        {
            cts.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[AiWorker] Disposing the drain CTS failed.");
        }

        TryDisposeRetiredDrainCts();
    }

    /// <summary>
    /// Arms the worker-owned drain timer. The drain CTS is NOT given a
    /// timer.
    /// </summary>
    /// <param name="delay">How long until the drain budget expires.</param>
    /// <param name="reason">Why the timer is being armed.</param>
    /// <returns>True when the timer was armed.</returns>
    private bool TryArmDrainTimer(TimeSpan delay, string reason)
    {
        lock (_gate)
        {
            // If the drain has already completed, or the cancellation was
            // already requested, there is nothing to arm — and no
            // reference is obtained that could subsequently be disposed.
            if (_drainPhase != DrainPhase.Active)
            {
                return false;
            }
        }

        // ── Outside the lock ───────────────────────────────────────────
        try
        {
            _drainTimer.Change(delay, Timeout.InfiniteTimeSpan);
            return true;
        }
        catch (ObjectDisposedException ex)
        {
            _logger.LogError(ex,
                "[AiWorker] The drain timer was disposed while arming (reason: {Reason}).",
                reason);
            return false;
        }
        catch (ArgumentOutOfRangeException ex)
        {
            _logger.LogError(ex,
                "[AiWorker] The drain timer delay {Delay} was rejected (reason: {Reason}).",
                delay,
                reason);
            return false;
        }
    }

    /// <summary>
    /// Marks the drain phase as completed, because the upstream operation
    /// has actually returned.
    /// </summary>
    private void CompleteDrainPhase()
    {
        lock (_gate)
        {
            // The upstream has ACTUALLY completed. This is not the same
            // thing as the cancellation having been requested.
            _drainPhase = DrainPhase.Completed;
        }
    }

    /// <summary>
    /// Cancels the host-deadline CTS, outside every lock.
    /// </summary>
    /// <param name="reason">Why the CTS is being cancelled.</param>
    /// <remarks>
    /// <c>CancelAsync()</c> is used so that the shutdown-signal thread is
    /// never blocked by the cancellation callbacks.
    /// </remarks>
    private void CancelHostDeadlineCts(string reason)
    {
        // ── Outside the lock ───────────────────────────────────────────
        try
        {
            var task = _hostDeadlineCts.CancelAsync();

            _ = ObserveHostDeadlineCancellationAsync(task, reason);
        }
        catch (ObjectDisposedException ex)
        {
            _logger.LogError(ex,
                "[AiWorker] The host-deadline CTS was disposed while cancelling (reason: {Reason}).",
                reason);
        }
    }

    /// <summary>
    /// Observes the host-deadline CTS's cancellation task, so no exception
    /// is ever left unobserved.
    /// </summary>
    /// <param name="task">The task returned by <c>CancelAsync()</c>.</param>
    /// <param name="reason">Why the CTS was cancelled.</param>
    private async Task ObserveHostDeadlineCancellationAsync(Task task, string reason)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "[AiWorker] The host-deadline cancellation failed (reason: {Reason}).",
                reason);
        }
    }

    // ---------------------------------------------------------------------
    // The budget arithmetic
    // ---------------------------------------------------------------------

    /// <summary>
    /// The delay before the next attempt, for a failed attempt.
    /// </summary>
    /// <param name="attemptCount">The attempt that just failed.</param>
    /// <param name="options">The job options.</param>
    /// <returns>
    /// <c>min(RetryBaseDelaySeconds × 2^(attempt-1), RetryMaxDelaySeconds)</c>.
    /// </returns>
    /// <remarks>
    /// The exponent is bounded so that a large attempt count cannot
    /// overflow the shift.
    /// </remarks>
    public static TimeSpan ComputeBackoffDelay(int attemptCount, AiGenerationJobOptions options)
    {
        var baseDelay = options.EffectiveRetryBaseDelaySeconds;
        var ceiling = options.EffectiveRetryMaxDelaySeconds;

        var attempt = attemptCount < 1 ? 1 : attemptCount;

        // 2^(attempt-1), bounded: the ceiling is at most an hour, so any
        // exponent beyond 30 is already over the ceiling.
        var exponent = Math.Min(attempt - 1, 30);

        var seconds = (double)baseDelay * Math.Pow(2, exponent);

        if (seconds > ceiling)
        {
            seconds = ceiling;
        }

        return TimeSpan.FromSeconds(seconds);
    }

    /// <summary>
    /// The delay the drain timer is armed with.
    /// </summary>
    /// <param name="hostTimeout">The host's shutdown timeout.</param>
    /// <returns>The arming delay, which is never negative.</returns>
    /// <remarks>
    /// The formula is
    /// <c>S − ε_allow − P − J</c>, where <c>S</c> is the host's shutdown
    /// timeout, <c>ε_allow</c> the allowance for the shutdown callbacks
    /// that run before the worker's, <c>P</c> the persistence budget, and
    /// <c>J</c> the safety jitter.
    /// <para>
    /// When the host imposes no ceiling, the worker's own fallback
    /// budget applies: the upstream's effective timeout, which is always
    /// finite.
    /// </para>
    /// </remarks>
    internal TimeSpan ComputeDrainDelay(TimeSpan hostTimeout)
    {
        var persistenceBudget = TimeSpan.FromSeconds(PersistenceBudgetSeconds);
        var jitter = TimeSpan.FromSeconds(DrainSafetyJitterSeconds);
        var allowance = TimeSpan.FromSeconds(ShutdownCallbackAllowanceSeconds);

        if (hostTimeout == Timeout.InfiniteTimeSpan)
        {
            // The host imposes no ceiling. The worker's own fallback
            // budget is the upstream's effective timeout, which bounds
            // the drain.
            var fallback = TimeSpan.FromSeconds(_upstreamOptions.Value.EffectiveTimeoutSeconds);

            var fallbackDelay = fallback - persistenceBudget - jitter;

            return fallbackDelay > TimeSpan.Zero ? fallbackDelay : TimeSpan.Zero;
        }

        var delay = hostTimeout - allowance - persistenceBudget - jitter;

        return delay > TimeSpan.Zero ? delay : TimeSpan.Zero;
    }

    // ---------------------------------------------------------------------
    // The loop's delays
    // ---------------------------------------------------------------------

    /// <summary>
    /// Waits for the poll interval, or until the shutdown begins.
    /// </summary>
    /// <param name="stoppingToken">The host's stopping token.</param>
    /// <remarks>
    /// The wait ends early when the shutdown signal fires, so a stopping
    /// host is not held here for the whole interval.
    /// </remarks>
    private async Task DelayForPollIntervalAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(_jobOptions.Value.EffectivePollIntervalSeconds);

        try
        {
            await Task
                .WhenAny(
                    Task.Delay(interval, stoppingToken),
                    _shutdownSignal.Task)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The delay was cancelled by the host. The loop's own
            // condition handles it.
        }
    }

    /// <summary>
    /// The retention window applied to a job this worker moves to a
    /// terminal state.
    /// </summary>
    /// <returns>The retention window.</returns>
    private TimeSpan RetentionWindow() =>
        TimeSpan.FromHours(_jobOptions.Value.EffectiveRetentionHours);

    /// <inheritdoc />
    public override void Dispose()
    {
        // The drain timer is disposed here. Timer.Dispose() does not wait
        // for an in-flight callback, so a late callback is possible — and
        // it is safe, because it only touches _gate-protected state and
        // finds a phase that is not Active.
        _drainTimer.Dispose();

        // The retired drain CTSs are disposed here. The current one is
        // disposed only through its own predicate, because its
        // cancellation observer may still be running.
        List<CancellationTokenSource> retired;

        lock (_gate)
        {
            retired = new List<CancellationTokenSource>(_retiredDrainCts);
            _retiredDrainCts.Clear();
        }

        foreach (var cts in retired)
        {
            try
            {
                cts.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[AiWorker] Disposing a retired drain CTS failed.");
            }
        }

        try
        {
            _hostDeadlineCts.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[AiWorker] Disposing the host-deadline CTS failed.");
        }

        base.Dispose();
    }
}
