using Repos.Models;
using Services.DTOs;

namespace Services.Interfaces;

/// <summary>
/// Owns the lifecycle of the asynchronous AI description-generation jobs.
/// </summary>
/// <remarks>
/// <para>
/// This service is the only component that writes an AI generation job row.
/// It owns job creation, owner-scoped retrieval, the conditional state
/// transitions, cancellation, draft persistence and the retention deadline.
/// </para>
/// <para>
/// <b>Every operation is owner-scoped.</b> The <c>UserId</c> predicate is
/// part of the query, never a post-filter, and a job belonging to another
/// Admin is reported as "not found" rather than "forbidden" — a 403 would
/// confirm the job's existence to a non-owner.
/// </para>
/// <para>
/// <b>Every state transition is conditional.</b> The transition methods
/// update the row only when it is still in the expected source status, so a
/// job that was moved by somebody else — cancelled, already terminal, or
/// removed with its owner — is reported as "not applied" and the caller
/// discards its write. The service never re-inserts a job row and never
/// issues an unconditional update on a job it owns.
/// </para>
/// <para>
/// <b>No upstream call happens on any of these paths.</b> The service is
/// HTTP-free by construction; the upstream call belongs to the worker.
/// </para>
/// </remarks>
public interface IAiGenerationJobService
{
    /// <summary>
    /// Creates a queued job for the given owner.
    /// </summary>
    /// <param name="ownerId">The owning Admin's identifier.</param>
    /// <param name="request">The creation request.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The created job.</returns>
    /// <remarks>
    /// The new row is <c>Queued</c>, with <c>Stage = null</c>,
    /// <c>AttemptCount = 0</c>, <c>CancelRequested = false</c>,
    /// <c>NextAttemptAt = null</c> and <c>ExpiresAt = null</c>.
    /// <para>
    /// For an <c>Edit</c> job the target product is loaded and checked — it
    /// must exist and must not be soft-deleted — and its current name is
    /// copied into the job's <c>ProductName</c>. A client-supplied name for
    /// an <c>Edit</c> job is ignored.
    /// </para>
    /// <para>
    /// The database's partial unique index on <c>UserId</c> for active
    /// statuses enforces one active job per Admin, so a second concurrent
    /// submission raises a unique-violation that the middleware maps to
    /// HTTP 409.
    /// </para>
    /// </remarks>
    /// <exception cref="Services.Implementations.ApiException">
    /// The request is invalid, or the target product does not exist or is
    /// soft-deleted. Thrown with HTTP 400.
    /// </exception>
    Task<AiGenerationJobs> CreateJobAsync(
        Guid ownerId,
        AdminAiCreateGenerationJobRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Loads one job owned by the given owner.
    /// </summary>
    /// <param name="ownerId">The owning Admin's identifier.</param>
    /// <param name="jobId">The job's identifier.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The job, or <c>null</c> when it does not exist or is not
    /// owned by the given owner.</returns>
    Task<AiGenerationJobs?> GetJobAsync(
        Guid ownerId,
        Guid jobId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Loads the owner's active job and their most recent jobs, newest
    /// first.
    /// </summary>
    /// <param name="ownerId">The owning Admin's identifier.</param>
    /// <param name="recentCount">How many recent jobs to return.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The active job (if any) and the recent jobs.</returns>
    Task<(AiGenerationJobs? ActiveJob, List<AiGenerationJobs> RecentJobs)> GetOwnerJobsAsync(
        Guid ownerId,
        int recentCount = 10,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Persists the Admin's edited draft on a job the owner still holds.
    /// </summary>
    /// <param name="ownerId">The owning Admin's identifier.</param>
    /// <param name="jobId">The job's identifier.</param>
    /// <param name="editedDraft">The full edited draft text.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>
    /// The updated job, or <c>null</c> when the job does not exist, is not
    /// owned by the given owner, or has not completed successfully. A draft
    /// may only be edited on a successfully completed job.
    /// </returns>
    Task<AiGenerationJobs?> SaveDraftAsync(
        Guid ownerId,
        Guid jobId,
        string editedDraft,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Permanently discards the persisted draft on a job the owner holds.
    /// </summary>
    /// <param name="ownerId">The owning Admin's identifier.</param>
    /// <param name="jobId">The job's identifier.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>
    /// The job after the discard, or <c>null</c> when the job does not
    /// exist, is not owned by the given owner, or is not eligible for a
    /// draft discard.
    /// </returns>
    /// <remarks>
    /// <para>
    /// <b>The job record is preserved.</b> The row, its identifier, its
    /// owner, its status, its timestamps and its <c>ReplacementJobId</c>
    /// link all survive. The job is never deleted and its status is never
    /// changed — a discarded job is still a <c>Completed</c> job in the
    /// Admin's history.
    /// </para>
    /// <para>
    /// <b>Both content columns are cleared.</b> The generated
    /// <c>Result</c> and the Admin's <c>EditedDraft</c> are cleared
    /// together. The frontend restores the most recent <c>Completed</c>
    /// job on page load and derives its working copy from the draft when
    /// one exists and from the generated result otherwise, so clearing
    /// only the draft would let the discarded translation reappear on the
    /// next refresh.
    /// </para>
    /// <para>
    /// <b>The same eligibility rule as the draft save.</b> Only a
    /// <c>Completed</c> job may have its draft discarded, and the owner
    /// predicate is part of the statement — a job belonging to another
    /// Admin is never touched and is reported as "not found" rather than
    /// "forbidden".
    /// </para>
    /// <para>
    /// <b>The operation is idempotent.</b> Discarding an already-discarded
    /// job succeeds and changes nothing.
    /// </para>
    /// </remarks>
    Task<AiGenerationJobs?> DiscardDraftAsync(
        Guid ownerId,
        Guid jobId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Requests cancellation of a job.
    /// </summary>
    /// <param name="ownerId">The owning Admin's identifier.</param>
    /// <param name="jobId">The job's identifier.</param>
    /// <param name="retention">The retention window applied to a job this
    /// call moves to a terminal state.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>
    /// The job after the request, and whether the job was already terminal
    /// <c>Cancelled</c> as a result of this call. A queued job — including a
    /// job waiting for a retry — is cancelled immediately and becomes
    /// terminal. A processing job only records the request; the worker
    /// still holds the slot until the outstanding upstream request has
    /// genuinely returned.
    /// </returns>
    /// <remarks>
    /// <para>
    /// <b>The operation is idempotent.</b> A repeated request against a
    /// job that is already <c>Cancelled</c> succeeds and reports
    /// <c>AlreadyCancelled = true</c>, exactly as the first request did.
    /// The caller's intent — "this job must not generate" — is already
    /// satisfied, so a repeated cancellation is never reported as a
    /// conflict.
    /// </para>
    /// <para>
    /// A repeated request against a still-<c>Processing</c> job writes
    /// the same durable flag and changes nothing, and still reports
    /// <c>AlreadyCancelled = false</c> — because the upstream request is
    /// still in flight, so the cancellation is still only
    /// <i>requested</i>.
    /// </para>
    /// </remarks>
    /// <exception cref="Services.Implementations.ApiException">
    /// The job does not exist, is not owned by the given owner, or is
    /// already terminal in a state that cannot be cancelled. Thrown with
    /// HTTP 404 or HTTP 409.
    /// </exception>
    Task<(AiGenerationJobs Job, bool AlreadyCancelled)> RequestCancellationAsync(
        Guid ownerId,
        Guid jobId,
        TimeSpan retention,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a new job that replaces a terminal job.
    /// </summary>
    /// <param name="ownerId">The owning Admin's identifier.</param>
    /// <param name="jobId">The terminal job to replace.</param>
    /// <param name="request">
    /// The optional Steam identity the replacement job is generated for.
    /// <c>null</c> means the legacy request: no identity was supplied, so
    /// the replaced job's own identity is preserved.
    /// </param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The newly created job.</returns>
    /// <remarks>
    /// <para>
    /// <b>A manual retry creates a NEW row.</b> It never resets, revives
    /// or reactivates the old one. The old job is preserved for its
    /// retention period so that its history — including its failure code
    /// and its Admin-edited draft — remains readable. The new row carries
    /// a fresh <c>Id</c>, a <c>Status</c> of <c>Queued</c>,
    /// <c>AttemptCount = 0</c>, <c>NextAttemptAt = null</c>, and a
    /// <c>ReplacementJobId</c> pointing at the job it replaces.
    /// </para>
    /// <para>
    /// The operation type and the product id are copied from the job being
    /// replaced.
    /// </para>
    /// <para>
    /// <b>The Steam identity is one atomic pair.</b> The App ID and the
    /// product name are supplied together or not at all:
    /// </para>
    /// <list type="bullet">
    /// <item><description>
    /// Neither field supplied — the legacy request — preserves the
    /// replaced job's own App ID and product name.
    /// </description></item>
    /// <item><description>
    /// Both fields supplied and valid — the replacement job is generated
    /// for that pair.
    /// </description></item>
    /// <item><description>
    /// The App ID supplied without a valid name, or the name supplied
    /// without an App ID — <b>rejected</b>. A partial pair never silently
    /// reuses the replaced job's identity.
    /// </description></item>
    /// <item><description>
    /// An out-of-range App ID, or a name longer than the maximum — <b>rejected</b>.
    /// </description></item>
    /// </list>
    /// <para>
    /// <b>The validation happens before anything is persisted.</b> A
    /// rejected request creates no row, does not touch the replaced job,
    /// does not alter its <c>ReplacementJobId</c> and does not consume the
    /// Admin's one-active-job slot.
    /// </para>
    /// <para>
    /// Only a <b>terminal</b> job may be retried. A job that is still
    /// active is refused: the one-active-job rule already covers the
    /// Admin's slot, and re-running an active job would be ambiguous.
    /// </para>
    /// </remarks>
    /// <exception cref="Services.Implementations.ApiException">
    /// The job does not exist, is not owned by the given owner, or is not
    /// in a terminal state. Thrown with HTTP 404 or HTTP 409. The
    /// supplied identity is incomplete or invalid — thrown with HTTP 400.
    /// </exception>
    Task<AiGenerationJobs> RetryJobAsync(
        Guid ownerId,
        Guid jobId,
        AdminAiRetryGenerationJobRequest? request = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves a queued job to <c>Processing</c> and records the attempt.
    /// </summary>
    /// <param name="jobId">The job's identifier.</param>
    /// <param name="stage">The stage to record, normally
    /// <c>FetchingData</c>.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>
    /// The updated job, or <c>null</c> when the job was no longer claimable
    /// — it was cancelled, removed with its owner, or already terminal.
    /// </returns>
    /// <remarks>
    /// The update is conditional on the job still being <c>Queued</c> and
    /// not cancel-requested. It also increments <c>AttemptCount</c>, sets
    /// <c>StartedAt</c> on the first processing start only, and clears
    /// <c>NextAttemptAt</c>, so the attempt bookkeeping and the status can
    /// never disagree.
    /// </remarks>
    Task<AiGenerationJobs?> MarkProcessingAsync(
        Guid jobId,
        string stage,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Records a progress detail on a processing job.
    /// </summary>
    /// <param name="jobId">The job's identifier.</param>
    /// <param name="progressMessage">The progress detail.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>
    /// True when the job was still processing and the message was written;
    /// false when the job had already moved on.
    /// </returns>
    /// <remarks>
    /// The stage is deliberately not changed. The stage stays
    /// <c>FetchingData</c> for the whole upstream request.
    /// </remarks>
    Task<bool> UpdateProgressAsync(
        Guid jobId,
        string? progressMessage,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Completes a processing job with its result and its retention
    /// deadline.
    /// </summary>
    /// <param name="jobId">The job's identifier.</param>
    /// <param name="result">The serialised generation result, written
    /// through an explicitly-typed <c>jsonb</c> parameter.</param>
    /// <param name="stage">The last stage reached.</param>
    /// <param name="retention">The retention window.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>
    /// True when the job was still processing and the result was written;
    /// false when the job had already moved on, in which case the caller
    /// must discard the result.
    /// </returns>
    /// <remarks>
    /// This is the late-result guard. A job that was cancelled, that
    /// already reached a terminal state, or whose owner was deleted
    /// (which removes the row) all produce a 0-rows outcome, and the caller
    /// discards the result.
    /// </remarks>
    Task<bool> CompleteAsync(
        Guid jobId,
        string? result,
        string? stage,
        TimeSpan retention,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Fails a processing job with a stable error code and its retention
    /// deadline.
    /// </summary>
    /// <param name="jobId">The job's identifier.</param>
    /// <param name="errorCode">The stable, safe, machine-readable error
    /// code.</param>
    /// <param name="errorMessage">The safe Admin-facing message.</param>
    /// <param name="stage">The last stage reached.</param>
    /// <param name="retention">The retention window.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>
    /// True when the job was still processing and the failure was written;
    /// false when the job had already moved on.
    /// </returns>
    Task<bool> FailAsync(
        Guid jobId,
        string errorCode,
        string? errorMessage,
        string? stage,
        TimeSpan retention,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Releases a processing job back to <c>Queued</c> with a backoff
    /// deadline, for a transient failure whose attempts remain.
    /// </summary>
    /// <param name="jobId">The job's identifier.</param>
    /// <param name="nextAttemptAt">The earliest time the job may be
    /// re-claimed.</param>
    /// <param name="errorCode">The stable error code.</param>
    /// <param name="errorMessage">The safe Admin-facing message.</param>
    /// <param name="stage">The last stage reached.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>
    /// True when the job was still processing and the backoff was recorded;
    /// false when the job had already moved on.
    /// </returns>
    /// <remarks>
    /// The job stays <c>Queued</c>, never <c>Processing</c>: a job waiting
    /// for a retry is active, it still occupies its Admin's one-active-job
    /// slot, and the retention sweep must not touch it. <c>CompletedAt</c>
    /// and <c>ExpiresAt</c> are deliberately left untouched.
    /// </remarks>
    Task<bool> ScheduleRetryAsync(
        Guid jobId,
        DateTime nextAttemptAt,
        string errorCode,
        string? errorMessage,
        string? stage,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Acknowledges a cancellation on a processing job, moving it to the
    /// terminal <c>Cancelled</c> state.
    /// </summary>
    /// <param name="jobId">The job's identifier.</param>
    /// <param name="retention">The retention window.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>
    /// True when the job was still processing and the cancellation was
    /// acknowledged; false when the job had already moved on.
    /// </returns>
    /// <remarks>
    /// This is only called by the worker once the outstanding upstream
    /// request has genuinely returned. The global worker slot is released
    /// only after this write succeeds.
    /// </remarks>
    Task<bool> AcknowledgeCancellationAsync(
        Guid jobId,
        TimeSpan retention,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Claims the next eligible queued job, atomically.
    /// </summary>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>
    /// The claimed job, or <c>null</c> when no job was eligible.
    /// </returns>
    /// <remarks>
    /// <para>
    /// <b>One short transaction, two statements.</b> The selection uses
    /// <c>FOR UPDATE SKIP LOCKED</c> and the conditional update runs in the
    /// same transaction, so the row lock is held from the select until the
    /// commit. The transaction contains <b>only</b> those two statements:
    /// no inference, no HTTP call, no Steam retrieval, no long-running
    /// operation of any kind.
    /// </para>
    /// <para>
    /// <b>Eligibility.</b> A job is claimable when it is
    /// <c>Queued</c>, not cancel-requested, and its backoff has elapsed
    /// (<c>NextAttemptAt</c> is null or in the past). A job still waiting
    /// out its backoff is invisible to the claim query, so it does not
    /// delay a later eligible job.
    /// </para>
    /// <para>
    /// <b>FIFO.</b> The ordering is <c>"CreatedAt" ASC, "Id" ASC</c>. The
    /// <c>Id</c> tie-breaker is deterministic but not time-ordered, so it
    /// only breaks ties arbitrarily but consistently.
    /// </para>
    /// <para>
    /// <b>The claim's side effects.</b> The status becomes
    /// <c>Processing</c>, the stage becomes <c>FetchingData</c>, the
    /// attempt count is incremented, <c>NextAttemptAt</c> is cleared, and
    /// <c>StartedAt</c> is set on the first processing start only.
    /// </para>
    /// </remarks>
    Task<AiGenerationJobWorkItem?> ClaimNextJobAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Fails every job that was left <c>Processing</c> by a previous run
    /// of the backend.
    /// </summary>
    /// <param name="retention">The retention window applied to the
    /// interrupted jobs.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The number of rows that were transitioned.</returns>
    /// <remarks>
    /// <para>
    /// This runs once, before the claim loop begins, so it can never fail
    /// a job the current process has claimed. Every affected row becomes
    /// <c>Failed</c> with the stable error code
    /// <c>interrupted_by_restart</c>, a sanitised message, and terminal
    /// timestamps and expiry.
    /// </para>
    /// <para>
    /// <b>Queued jobs are not touched</b> — including a job waiting for a
    /// retry, whose <c>NextAttemptAt</c> therefore survives the restart.
    /// </para>
    /// <para>
    /// <b>This is only safe under the single-backend-instance
    /// constraint.</b> The predicate has no instance discriminator, so
    /// with two backend instances one instance's startup would falsely
    /// fail the other instance's live job.
    /// </para>
    /// </remarks>
    Task<int> ReconcileInterruptedJobsAsync(
        TimeSpan retention,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Loads one job for the worker, without an owner predicate.
    /// </summary>
    /// <param name="jobId">The job's identifier.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>
    /// The job, or <c>null</c> when the row no longer exists — for example
    /// because its owner was deleted and the row was cascaded away.
    /// </returns>
    /// <remarks>
    /// The worker uses this to re-read a claimed job after the upstream
    /// call has returned, so it can observe the durable
    /// <c>CancelRequested</c> flag and the job's current status before
    /// deciding what to persist.
    /// </remarks>
    Task<AiGenerationJobWorkItem?> GetJobForWorkerAsync(
        Guid jobId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Selects the rows the retention sweep may delete — safety boundary 1.
    /// </summary>
    /// <param name="nowUtc">The instant the deadline is compared against,
    /// in UTC.</param>
    /// <param name="batchSize">The maximum number of candidates to
    /// return.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The candidate rows, oldest deadline first.</returns>
    /// <remarks>
    /// <para>
    /// The query applies the complete eligibility predicate: a terminal
    /// status, a non-null deadline at or before <paramref name="nowUtc"/>,
    /// and a null <c>NextAttemptAt</c>.
    /// </para>
    /// <para>
    /// The projection is deliberately minimal — the identifier, the status,
    /// the deadline and the retry schedule. The result payload, the draft
    /// and the error message are never loaded, so the sweep's memory
    /// footprint is bounded by the candidate count rather than by the
    /// size of the retained content.
    /// </para>
    /// </remarks>
    Task<IReadOnlyList<AiGenerationJobCleanupCandidate>> SelectCleanupCandidatesAsync(
        DateTime nowUtc,
        int batchSize,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes one candidate row, re-asserting the eligibility predicate in
    /// the delete statement — safety boundary 3.
    /// </summary>
    /// <param name="jobId">The candidate row's identifier.</param>
    /// <param name="nowUtc">The instant the deadline is compared against,
    /// in UTC.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>
    /// True when the row was deleted; false when the row no longer
    /// satisfied the predicate and was therefore left alone.
    /// </returns>
    /// <remarks>
    /// The predicate is asserted at the storage layer, so a row whose state
    /// changed concurrently — re-queued, claimed, or given a retry
    /// schedule — affects zero rows and survives the sweep.
    /// </remarks>
    Task<bool> DeleteExpiredJobAsync(
        Guid jobId,
        DateTime nowUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes terminal jobs whose retention deadline has passed.
    /// </summary>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The number of rows removed.</returns>
    /// <remarks>
    /// <para>
    /// <b>This is the single-statement form of the sweep.</b> It carries
    /// the complete eligibility predicate — the terminal-status list, the
    /// non-null and passed deadline, and the null retry schedule — so it
    /// is safe on its own.
    /// </para>
    /// <para>
    /// The hosted cleanup service does <b>not</b> use this form. It uses
    /// <see cref="SelectCleanupCandidatesAsync"/> and
    /// <see cref="DeleteExpiredJobAsync"/>, which additionally assert the
    /// predicate at the in-memory boundary and re-assert it in the delete
    /// statement itself, so a concurrent state change cannot remove a row
    /// that has just become active again.
    /// </para>
    /// <para>
    /// Active jobs are excluded by the expiry predicate and by the
    /// terminal-status list, and by the database's
    /// <c>CHK_AiGenerationJobs_Active_NoExpiry</c> constraint. A job
    /// waiting for a retry is excluded by the null retry schedule as
    /// well.
    /// </para>
    /// </remarks>
    Task<int> DeleteExpiredAsync(CancellationToken cancellationToken = default);
}
