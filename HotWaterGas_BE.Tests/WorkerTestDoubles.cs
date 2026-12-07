using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Repos.Models;
using Services.DTOs;
using Services.Interfaces;

namespace HotWaterGas_BE.Tests;

/// <summary>
/// A scriptable stand-in for <see cref="IProductAiDescriptionGenerator"/>.
/// </summary>
/// <remarks>
/// It records what the worker asked for and never contacts anything. The
/// key property for the worker's tests is that it can hold the call open
/// until the test releases it, so the worker can be observed while the
/// upstream request is genuinely in flight — which is the state every
/// shutdown and cancellation test needs.
/// </remarks>
public sealed class ScriptedAiGenerator : IProductAiDescriptionGenerator
{
    /// <summary>The requests the generator received.</summary>
    public List<AdminAiGenerateDescriptionRequest> Requests { get; } = new();

    /// <summary>The cancellation tokens the generator received.</summary>
    public List<CancellationToken> Tokens { get; } = new();

    /// <summary>The response returned when the call is allowed to complete.</summary>
    public AiDescriptionTranslationResponse Response { get; set; } = new()
    {
        SchemaVersion = "3",
        Description = new AiTranslatedDescriptionDto { Text = "Mô tả tiếng Việt." },
    };

    /// <summary>When set, the call throws this instead of returning.</summary>
    public Exception? ExceptionToThrow { get; set; }

    /// <summary>
    /// When set, the call blocks until this gate is opened, then returns
    /// the response. This models an upstream inference that is genuinely
    /// in flight.
    /// </summary>
    public TaskCompletionSource<bool>? Gate { get; set; }

    /// <summary>
    /// Whether the generator should observe the caller's token and abort
    /// when it is cancelled.
    /// </summary>
    /// <remarks>
    /// The default is <see langword="false"/>, which models an upstream
    /// that ignores the token: the .NET request may be abandoned, but the
    /// inference continues server-side. That is the real behaviour, and
    /// it is why the worker must never cancel the upstream request itself.
    /// </remarks>
    public bool ObserveCancellation { get; set; }

    /// <summary>How many times the generator was called.</summary>
    public int CallCount => Requests.Count;

    /// <summary>The token the generator received on its last call.</summary>
    public CancellationToken LastToken => Tokens.Count > 0 ? Tokens[^1] : default;

    public async Task<AiDescriptionTranslationResponse> GenerateDescriptionAsync(
        AdminAiGenerateDescriptionRequest request,
        CancellationToken cancellationToken = default)
    {
        Requests.Add(request);
        Tokens.Add(cancellationToken);

        if (Gate is not null)
        {
            if (ObserveCancellation)
            {
                // The upstream observes the token and aborts.
                var cancelled = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);

                using var registration = cancellationToken.Register(
                    static state => ((TaskCompletionSource<bool>)state!).TrySetResult(true),
                    cancelled);

                var completed = await Task.WhenAny(Gate.Task, cancelled.Task).ConfigureAwait(false);

                if (completed == cancelled.Task)
                {
                    // The upstream aborted: it observed the cancellation.
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
            else
            {
                // The upstream ignores the token: the inference runs to its
                // own conclusion.
                await Gate.Task.ConfigureAwait(false);
            }
        }

        if (ExceptionToThrow is not null)
        {
            throw ExceptionToThrow;
        }

        return Response;
    }

    public AiUpstreamFailure ClassifyFailure(int status, string? envelopeCode) =>
        AiUpstreamFailureClassifier.ClassifyFromCode(status, envelopeCode);
}

/// <summary>
/// A recording stand-in for <see cref="IAiGenerationJobService"/> that
/// models a small in-memory queue of jobs.
/// </summary>
/// <remarks>
/// It implements the worker's own surface — the claim, the reconciliation
/// and the conditional writes — with the same rules the real service
/// applies, so the worker's behaviour can be asserted without a
/// database.
/// </remarks>
public sealed class InMemoryJobService : IAiGenerationJobService
{
    /// <summary>
    /// The statuses a job is seeded with, when the double stages it.
    /// </summary>
    /// <remarks>
    /// By default every job the double sees enters the queue as
    /// <c>Queued</c>, exactly as a freshly inserted row does. A test that
    /// needs a row to start in another state — a job that was cancelled
    /// before the worker ever polled, for instance — seeds it here.
    /// </remarks>
    public Dictionary<Guid, string> SeededStatuses { get; } = new();

    /// <summary>
    /// The mutable state of one job row, mirroring the database's state
    /// machine.
    /// </summary>
    private sealed class JobState
    {
        public AiGenerationJobWorkItem WorkItem { get; init; }

        public string Status { get; set; } = AiGenerationJobStatuses.Queued;

        public DateTime? NextAttemptAt { get; set; }

        public bool CancelRequested { get; set; }
    }

    /// <summary>The jobs the worker can see.</summary>
    public List<AiGenerationJobWorkItem> Jobs { get; } = new();

    /// <summary>The methods the worker called, in order.</summary>
    public List<string> Calls { get; } = new();

    /// <summary>The stages written by the worker.</summary>
    public List<string?> WrittenStages { get; } = new();

    /// <summary>
    /// The result payloads written by the worker, in order.
    /// </summary>
    /// <remarks>
    /// A payload is the **whole** persisted draft — the serialised
    /// translation response, including the product name the worker
    /// stamped into it. A test reads it to assert what the draft
    /// actually carries.
    /// </remarks>
    public List<string?> WrittenResults { get; } = new();

    /// <summary>The progress messages written by the worker.</summary>
    public List<string?> WrittenProgressMessages { get; } = new();

    /// <summary>The <c>NextAttemptAt</c> values written by the worker.</summary>
    public List<DateTime> WrittenNextAttemptAt { get; } = new();

    /// <summary>The error codes written by the worker.</summary>
    public List<string?> WrittenErrorCodes { get; } = new();

    /// <summary>The number of times the claim was attempted.</summary>
    public int ClaimCallCount { get; private set; }

    /// <summary>The number of times the reconciliation was attempted.</summary>
    public int ReconciliationCallCount { get; private set; }

    /// <summary>When true, the claim returns a job even after it was claimed once.</summary>
    public bool ClaimAlwaysSucceeds { get; set; }

    /// <summary>When true, the completion write affects zero rows.</summary>
    public bool CompletionAffectsNoRows { get; set; }

    /// <summary>When true, the cancellation acknowledgement affects zero rows.</summary>
    public bool AcknowledgementAffectsNoRows { get; set; }

    /// <summary>When true, the retry write affects zero rows.</summary>
    public bool RetryAffectsNoRows { get; set; }

    /// <summary>When set, every method throws this instead of returning.</summary>
    public Exception? ExceptionToThrow { get; set; }

    /// <summary>
    /// When true, the outcome's writes throw an
    /// <see cref="ObjectDisposedException"/>, as a write against a
    /// disposed root provider would.
    /// </summary>
    public bool WriteThrowsObjectDisposed { get; set; }

    /// <summary>The order in which the worker-side methods were called.</summary>
    public List<string> CallOrder => Calls;

    /// <summary>The jobs that were completed.</summary>
    public List<Guid> CompletedJobIds { get; } = new();

    /// <summary>The jobs that were acknowledged as cancelled.</summary>
    public List<Guid> CancelledJobIds { get; } = new();

    /// <summary>The jobs that were failed.</summary>
    public List<Guid> FailedJobIds { get; } = new();

    /// <summary>The jobs that were scheduled for a retry.</summary>
    public List<Guid> RetriedJobIds { get; } = new();

    /// <summary>
    /// The status a job currently holds in the in-memory store.
    /// </summary>
    /// <param name="jobId">The job's identifier.</param>
    /// <returns>The status, or <c>null</c> when the job is unknown.</returns>
    /// <remarks>
    /// It lets a test assert that a failed notification did not disturb
    /// the persisted state.
    /// </remarks>
    public string? StatusOf(Guid jobId) =>
        _states.TryGetValue(jobId, out var state) ? state.Status : null;

    /// <summary>
    /// The backoff deadlines of the jobs that are waiting out a retry.
    /// </summary>
    /// <remarks>
    /// A job whose deadline has not elapsed is invisible to the claim,
    /// exactly as the claim query's <c>NextAttemptAt</c> predicate makes
    /// it invisible.
    /// </remarks>
    public Dictionary<Guid, DateTime> DelayedUntil { get; } = new();

    /// <summary>
    /// Whether the durable <c>CancelRequested</c> flag is set on the job.
    /// </summary>
    /// <remarks>
    /// The flag is observed on the <b>re-read</b> that follows the
    /// upstream call, which is where the worker discovers a cancellation
    /// that was requested while the request was in flight.
    /// </remarks>
    public bool CancelRequestedNow { get; set; }

    /// <summary>
    /// Requests the cancellation of a job, exactly as the HTTP cancel
    /// endpoint does: the durable flag is raised and the job's status is
    /// left alone.
    /// </summary>
    /// <param name="jobId">The job's identifier.</param>
    /// <remarks>
    /// The worker must observe this through the same durable read it
    /// uses for the outcome's persistence decision, so a test that raises
    /// the flag while the upstream request is in flight exercises the
    /// real propagation path.
    /// </remarks>
    public void RequestCancellation(Guid jobId)
    {
        if (_states.TryGetValue(jobId, out var state))
        {
            state.CancelRequested = true;
        }
    }

    /// <summary>
    /// Whether the durable <c>CancelRequested</c> flag is set on a
    /// particular job.
    /// </summary>
    /// <param name="jobId">The job's identifier.</param>
    /// <returns>The flag's value.</returns>
    public bool IsCancelRequested(Guid jobId) =>
        _states.TryGetValue(jobId, out var state) && state.CancelRequested;

    /// <summary>
    /// The rows the worker can see, and their state.
    /// </summary>
    private readonly Dictionary<Guid, JobState> _states = new();

    /// <summary>
    /// The rows the worker can see.
    /// </summary>
    private IEnumerable<JobState> Rows =>
        Jobs.Where(job => _states.ContainsKey(job.JobId)).Select(job => _states[job.JobId]);

    public Task<AiGenerationJobWorkItem?> ClaimNextJobAsync(CancellationToken cancellationToken = default)
    {
        ClaimCallCount++;
        Calls.Add(nameof(ClaimNextJobAsync));

        ThrowIfConfigured();

        // A job the worker has already seen enters the queue in the state
        // its last write left it in. The first time a job is staged it is
        // 'Queued'.
        foreach (var job in Jobs)
        {
            if (!_states.ContainsKey(job.JobId))
            {
                _states[job.JobId] = new JobState
                {
                    WorkItem = job,
                    Status = SeededStatuses.TryGetValue(job.JobId, out var seeded)
                        ? seeded
                        : AiGenerationJobStatuses.Queued,
                    CancelRequested = job.CancelRequested,
                };
            }
        }

        if (ClaimAlwaysSucceeds)
        {
            var unconditional = Rows.FirstOrDefault();

            if (unconditional is not null)
            {
                unconditional.Status = AiGenerationJobStatuses.Processing;

                return Task.FromResult<AiGenerationJobWorkItem?>(unconditional.WorkItem);
            }
        }

        // The claim's eligibility rules, in the claim's order:
        // queued, not cancel-requested, and the backoff has elapsed.
        var now = DateTime.UtcNow;

        var eligible = Rows
            .Where(row => row.Status == AiGenerationJobStatuses.Queued)
            .Where(row => !row.CancelRequested)
            .Where(row => !DelayedUntil.TryGetValue(row.WorkItem.JobId, out var nextAttemptAt)
                || nextAttemptAt <= now)
            .FirstOrDefault();

        if (eligible is null)
        {
            return Task.FromResult<AiGenerationJobWorkItem?>(null);
        }

        // The claim's side effects.
        eligible.Status = AiGenerationJobStatuses.Processing;
        eligible.NextAttemptAt = null;
        DelayedUntil.Remove(eligible.WorkItem.JobId);

        return Task.FromResult<AiGenerationJobWorkItem?>(eligible.WorkItem);
    }

    public Task<int> ReconcileInterruptedJobsAsync(
        TimeSpan retention, CancellationToken cancellationToken = default)
    {
        ReconciliationCallCount++;
        Calls.Add(nameof(ReconcileInterruptedJobsAsync));

        ThrowIfConfigured();

        return Task.FromResult(0);
    }

    public Task<AiGenerationJobWorkItem?> GetJobForWorkerAsync(
        Guid jobId, CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(GetJobForWorkerAsync));

        ThrowIfConfigured();

        var job = Jobs.FirstOrDefault(j => j.JobId == jobId);

        if (job is null)
        {
            return Task.FromResult<AiGenerationJobWorkItem?>(null);
        }

        // The durable cancellation flag may have been raised while the
        // upstream request was in flight.
        return Task.FromResult<AiGenerationJobWorkItem?>(new AiGenerationJobWorkItem
        {
            JobId = job.JobId,
            OwnerId = job.OwnerId,
            OperationType = job.OperationType,
            SteamAppId = job.SteamAppId,
            ProductId = job.ProductId,
            ProductName = job.ProductName,
            Status = _states.TryGetValue(job.JobId, out var state)
                ? state.Status
                : job.Status,
            Stage = job.Stage,
            ProgressMessage = job.ProgressMessage,
            AttemptCount = job.AttemptCount,
            CancelRequested = CancelRequestedNow || (state is not null && state.CancelRequested),
            UpdatedAt = job.UpdatedAt,
            CompletedAt = job.CompletedAt,
            ErrorCode = job.ErrorCode,
        });
    }

    public Task<bool> UpdateProgressAsync(
        Guid jobId, string? progressMessage, CancellationToken cancellationToken = default)
    {
        Calls.Add(nameof(UpdateProgressAsync));
        WrittenProgressMessages.Add(progressMessage);

        ThrowIfConfigured();

        return Task.FromResult(true);
    }

    public Task<bool> CompleteAsync(
        Guid jobId, string? result, string? stage, TimeSpan retention, CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured();
        ThrowIfWriteDisposed();

        Calls.Add(nameof(CompleteAsync));
        WrittenStages.Add(stage);
        CompletedJobIds.Add(jobId);

        // The persisted payload is captured, so a test can read what the
        // draft actually carries.
        WrittenResults.Add(result);

        if (CompletionAffectsNoRows)
        {
            return Task.FromResult(false);
        }

        if (_states.TryGetValue(jobId, out var state))
        {
            state.Status = AiGenerationJobStatuses.Completed;
        }

        return Task.FromResult(true);
    }

    public Task<bool> FailAsync(
        Guid jobId, string errorCode, string? errorMessage, string? stage, TimeSpan retention, CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured();
        ThrowIfWriteDisposed();

        Calls.Add(nameof(FailAsync));
        WrittenStages.Add(stage);
        WrittenErrorCodes.Add(errorCode);
        FailedJobIds.Add(jobId);

        if (_states.TryGetValue(jobId, out var state))
        {
            state.Status = AiGenerationJobStatuses.Failed;
        }

        return Task.FromResult(true);
    }

    public Task<bool> ScheduleRetryAsync(
        Guid jobId, DateTime nextAttemptAt, string errorCode, string? errorMessage, string? stage, CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured();
        ThrowIfWriteDisposed();

        Calls.Add(nameof(ScheduleRetryAsync));
        WrittenStages.Add(stage);
        WrittenErrorCodes.Add(errorCode);
        WrittenNextAttemptAt.Add(nextAttemptAt);
        RetriedJobIds.Add(jobId);

        if (RetryAffectsNoRows)
        {
            return Task.FromResult(false);
        }

        // The job returns to the queue and becomes invisible to the claim
        // until its backoff has elapsed.
        if (_states.TryGetValue(jobId, out var state))
        {
            state.Status = AiGenerationJobStatuses.Queued;
            state.NextAttemptAt = nextAttemptAt;
        }

        DelayedUntil[jobId] = nextAttemptAt;

        return Task.FromResult(true);
    }

    public Task<bool> AcknowledgeCancellationAsync(
        Guid jobId, TimeSpan retention, CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured();
        ThrowIfWriteDisposed();

        Calls.Add(nameof(AcknowledgeCancellationAsync));
        CancelledJobIds.Add(jobId);

        if (AcknowledgementAffectsNoRows)
        {
            return Task.FromResult(false);
        }

        if (_states.TryGetValue(jobId, out var state))
        {
            state.Status = AiGenerationJobStatuses.Cancelled;
        }

        return Task.FromResult(true);
    }

    // The Admin-facing surface the worker never touches.
    public Task<AiGenerationJobs> CreateJobAsync(
        Guid ownerId, AdminAiCreateGenerationJobRequest request, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The worker never creates a job.");

    public Task<AiGenerationJobs?> GetJobAsync(
        Guid ownerId, Guid jobId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The worker never reads an owner-scoped job.");

    public Task<(AiGenerationJobs? ActiveJob, List<AiGenerationJobs> RecentJobs)> GetOwnerJobsAsync(
        Guid ownerId, int recentCount = 10, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The worker never reads owner-scoped jobs.");

    public Task<AiGenerationJobs?> SaveDraftAsync(
        Guid ownerId, Guid jobId, string editedDraft, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The worker never saves a draft.");

    public Task<AiGenerationJobs?> DiscardDraftAsync(
        Guid ownerId, Guid jobId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The worker never discards a draft.");

    public Task<(AiGenerationJobs Job, bool AlreadyCancelled)> RequestCancellationAsync(
        Guid ownerId, Guid jobId, TimeSpan retention, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The worker never requests a cancellation.");

    public Task<AiGenerationJobs> RetryJobAsync(
        Guid ownerId, Guid jobId, AdminAiRetryGenerationJobRequest? request = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The worker never retries a job.");

    public Task<AiGenerationJobs?> MarkProcessingAsync(
        Guid jobId, string stage, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The worker claims through ClaimNextJobAsync.");

    public Task<int> DeleteExpiredAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Retention cleanup is a later stage.");

    public Task<IReadOnlyList<AiGenerationJobCleanupCandidate>> SelectCleanupCandidatesAsync(
        DateTime nowUtc, int batchSize, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The worker never selects cleanup candidates.");

    public Task<bool> DeleteExpiredJobAsync(
        Guid jobId, DateTime nowUtc, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The worker never deletes an expired job.");

    private void ThrowIfConfigured()
    {
        if (ExceptionToThrow is not null)
        {
            throw ExceptionToThrow;
        }
    }

    private void ThrowIfWriteDisposed()
    {
        if (WriteThrowsObjectDisposed)
        {
            throw new ObjectDisposedException("HotWaterGasDBContext");
        }
    }
}

/// <summary>
/// A scope factory that counts the scopes it creates and can be made to
/// fail.
/// </summary>
/// <remarks>
/// The scope count is what lets a test assert that no scope outlives the
/// upstream call: the worker must have disposed every scope it opened
/// before the generator returned.
/// </remarks>
public sealed class CountingScopeFactory : IServiceScopeFactory
{
    private readonly InMemoryJobService _jobService;

    /// <summary>How many scopes were created.</summary>
    public int ScopesCreated { get; private set; }

    /// <summary>How many scopes were disposed.</summary>
    public int ScopesDisposed { get; private set; }

    /// <summary>The scopes that are currently open.</summary>
    public int OpenScopes => ScopesCreated - ScopesDisposed;

    /// <summary>When set, <c>CreateScope</c> throws this.</summary>
    public Exception? ScopeCreationException { get; set; }

    public CountingScopeFactory(InMemoryJobService jobService)
    {
        _jobService = jobService;
    }

    public IServiceScope CreateScope()
    {
        if (ScopeCreationException is not null)
        {
            throw ScopeCreationException;
        }

        ScopesCreated++;

        return new CountingScope(this);
    }

    private sealed class CountingScope : IServiceScope
    {
        private readonly CountingScopeFactory _factory;

        public CountingScope(CountingScopeFactory factory)
        {
            _factory = factory;

            var provider = new SimpleServiceProvider(factory._jobService);

            ServiceProvider = provider;
        }

        public IServiceProvider ServiceProvider { get; }

        public void Dispose() => _factory.ScopesDisposed++;
    }

    /// <summary>
    /// A minimal provider that resolves the job service and nothing else.
    /// </summary>
    private sealed class SimpleServiceProvider : IServiceProvider
    {
        private readonly InMemoryJobService _jobService;

        public SimpleServiceProvider(InMemoryJobService jobService)
        {
            _jobService = jobService;
        }

        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(IAiGenerationJobService))
            {
                return _jobService;
            }

            return null;
        }
    }
}
