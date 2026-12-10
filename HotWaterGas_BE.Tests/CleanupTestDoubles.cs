using Microsoft.Extensions.DependencyInjection;
using Repos.Models;
using Services.DTOs;
using Services.Interfaces;

namespace HotWaterGas_BE.Tests;

/// <summary>
/// A recording stand-in for <see cref="IAiGenerationJobService"/> that
/// models the retention sweep's own surface — the candidate selection and
/// the conditional delete.
/// </summary>
/// <remarks>
/// <para>
/// The double applies the <b>same</b> eligibility rule the real service
/// applies, so a test can observe what the sweep would actually delete
/// without a database. It records every transition, the retention window
/// that was passed, and whether the transition wrote an expiry, so the
/// expiry assignment can be asserted at the transition level rather than
/// only at the SQL level.
/// </para>
/// <para>
/// The double also models the <b>concurrent state change</b>: when
/// <see cref="RefuseDeletes"/> is set, the conditional delete reports
/// zero rows affected, exactly as PostgreSQL would when the row's
/// predicate no longer matches.
/// </para>
/// </remarks>
public sealed class RecordingJobService : IAiGenerationJobService
{
    /// <summary>
    /// The candidates the sweep will be offered, in order.
    /// </summary>
    public List<AiGenerationJobCleanupCandidate> Candidates { get; } = new();

    /// <summary>
    /// When true, every conditional delete reports that it affected no
    /// rows.
    /// </summary>
    /// <remarks>
    /// This models a concurrent state change: the row's predicate no
    /// longer matches at the storage layer, so the delete is refused.
    /// </remarks>
    public bool RefuseDeletes { get; set; }

    /// <summary>When set, every method throws this instead of returning.</summary>
    public Exception? ExceptionToThrow { get; set; }

    /// <summary>How many times the candidate selection was attempted.</summary>
    public int CandidateSelectionCount { get; private set; }

    /// <summary>How many times the conditional delete was attempted.</summary>
    public int DeleteAttemptCount { get; private set; }

    /// <summary>The rows the conditional delete actually removed.</summary>
    public List<Guid> DeletedJobIds { get; } = new();

    /// <summary>The retention window the last transition was given.</summary>
    public TimeSpan LastRetention { get; private set; }

    /// <summary>The status the last transition wrote.</summary>
    public string? LastWrittenStatus { get; private set; }

    /// <summary>
    /// The status of the last transition that wrote an expiry, or
    /// <c>"None"</c> when the last transition wrote no expiry at all.
    /// </summary>
    public string LastExpiryWrittenStatus { get; private set; } = "None";

    /// <summary>Forgets everything the double has recorded.</summary>
    public void Reset()
    {
        LastRetention = TimeSpan.Zero;
        LastWrittenStatus = null;
        LastExpiryWrittenStatus = "None";
    }

    // ---------------------------------------------------------------------
    // The retention sweep's surface
    // ---------------------------------------------------------------------

    public Task<IReadOnlyList<AiGenerationJobCleanupCandidate>> SelectCleanupCandidatesAsync(
        DateTime nowUtc, int batchSize, CancellationToken cancellationToken = default)
    {
        CandidateSelectionCount++;

        ThrowIfConfigured();

        var eligible = Candidates
            .Where(c => c.IsEligibleAt(nowUtc))
            .Take(batchSize)
            .ToList();

        return Task.FromResult<IReadOnlyList<AiGenerationJobCleanupCandidate>>(eligible);
    }

    public Task<bool> DeleteExpiredJobAsync(
        Guid jobId, DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        DeleteAttemptCount++;

        ThrowIfConfigured();

        if (RefuseDeletes)
        {
            // The row's predicate no longer matches: the delete affects
            // zero rows and the row survives.
            return Task.FromResult(false);
        }

        DeletedJobIds.Add(jobId);

        Candidates.RemoveAll(c => c.JobId == jobId);

        return Task.FromResult(true);
    }

    public Task<int> DeleteExpiredAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(0);

    // ---------------------------------------------------------------------
    // The terminal transitions
    // ---------------------------------------------------------------------

    public Task<bool> CompleteAsync(
        Guid jobId, string? result, string? stage, TimeSpan retention, CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured();

        LastRetention = retention;
        LastWrittenStatus = AiGenerationJobStatuses.Completed;
        LastExpiryWrittenStatus = AiGenerationJobStatuses.Completed;

        return Task.FromResult(true);
    }

    public Task<bool> FailAsync(
        Guid jobId, string errorCode, string? errorMessage, string? stage, TimeSpan retention, CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured();

        LastRetention = retention;
        LastWrittenStatus = AiGenerationJobStatuses.Failed;
        LastExpiryWrittenStatus = AiGenerationJobStatuses.Failed;

        return Task.FromResult(true);
    }

    public Task<bool> AcknowledgeCancellationAsync(
        Guid jobId, TimeSpan retention, CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured();

        LastRetention = retention;
        LastWrittenStatus = AiGenerationJobStatuses.Cancelled;
        LastExpiryWrittenStatus = AiGenerationJobStatuses.Cancelled;

        return Task.FromResult(true);
    }

    public Task<(AiGenerationJobs Job, bool AlreadyCancelled)> RequestCancellationAsync(
        Guid ownerId, Guid jobId, TimeSpan retention, CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured();

        LastRetention = retention;
        LastWrittenStatus = AiGenerationJobStatuses.Cancelled;
        LastExpiryWrittenStatus = AiGenerationJobStatuses.Cancelled;

        return Task.FromResult((FakeAiGenerationJobService.NewJob(ownerId, AiGenerationJobStatuses.Cancelled), true));
    }

    public Task<bool> ScheduleRetryAsync(
        Guid jobId, DateTime nextAttemptAt, string errorCode, string? errorMessage, string? stage, CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured();

        LastWrittenStatus = AiGenerationJobStatuses.Queued;

        // The retry transition writes NO expiry. The marker is left at
        // "None" so a test can assert that the deadline was never
        // started.
        LastExpiryWrittenStatus = "None";

        return Task.FromResult(true);
    }

    public Task<AiGenerationJobs> CreateJobAsync(
        Guid ownerId, AdminAiCreateGenerationJobRequest request, CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured();

        LastWrittenStatus = AiGenerationJobStatuses.Queued;
        LastExpiryWrittenStatus = "None";

        return Task.FromResult(FakeAiGenerationJobService.NewJob(ownerId));
    }

    public Task<AiGenerationJobs?> MarkProcessingAsync(
        Guid jobId, string stage, CancellationToken cancellationToken = default)
    {
        ThrowIfConfigured();

        LastWrittenStatus = AiGenerationJobStatuses.Processing;
        LastExpiryWrittenStatus = "None";

        return Task.FromResult<AiGenerationJobs?>(null);
    }

    // ---------------------------------------------------------------------
    // The surface the sweep never touches
    // ---------------------------------------------------------------------

    public Task<AiGenerationJobs?> GetJobAsync(
        Guid ownerId, Guid jobId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The sweep never reads an owner-scoped job.");

    public Task<(AiGenerationJobs? ActiveJob, List<AiGenerationJobs> RecentJobs)> GetOwnerJobsAsync(
        Guid ownerId, int recentCount = 10, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The sweep never reads owner-scoped jobs.");

    public Task<AiGenerationJobs?> SaveDraftAsync(
        Guid ownerId, Guid jobId, string editedDraft, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The sweep never saves a draft.");

    public Task<AiGenerationJobs?> DiscardDraftAsync(
        Guid ownerId, Guid jobId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The sweep never discards a draft.");

    public Task<AiGenerationJobs> RetryJobAsync(
        Guid ownerId, Guid jobId, AdminAiRetryGenerationJobRequest? request = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The sweep never retries a job.");

    public Task<bool> UpdateProgressAsync(
        Guid jobId, string? progressMessage, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The sweep never writes progress.");

    public Task<AiGenerationJobWorkItem?> ClaimNextJobAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The sweep never claims a job.");

    public Task<int> ReconcileInterruptedJobsAsync(
        TimeSpan retention, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The sweep never reconciles.");

    public Task<AiGenerationJobWorkItem?> GetJobForWorkerAsync(
        Guid jobId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The sweep never reads a work item.");

    private void ThrowIfConfigured()
    {
        if (ExceptionToThrow is not null)
        {
            throw ExceptionToThrow;
        }
    }
}

/// <summary>
/// A scope factory that counts the scopes it creates and resolves the
/// recording job service.
/// </summary>
/// <remarks>
/// The scope count is what lets a test assert that the cleanup service
/// does not retain a scoped service for the lifetime of the hosted
/// service: every scope it opens must be disposed before the next tick.
/// </remarks>
public sealed class CleanupScopeFactory : IServiceScopeFactory
{
    private readonly RecordingJobService _jobService;

    /// <summary>How many scopes were created.</summary>
    public int ScopesCreated { get; private set; }

    /// <summary>How many scopes were disposed.</summary>
    public int ScopesDisposed { get; private set; }

    /// <summary>The scopes that are currently open.</summary>
    public int OpenScopes => ScopesCreated - ScopesDisposed;

    /// <summary>When set, <c>CreateScope</c> throws this.</summary>
    public Exception? ScopeCreationException { get; set; }

    public CleanupScopeFactory(RecordingJobService jobService)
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

        return new CleanupCountingScope(this);
    }

    private sealed class CleanupCountingScope : IServiceScope
    {
        private readonly CleanupScopeFactory _factory;

        public CleanupCountingScope(CleanupScopeFactory factory)
        {
            _factory = factory;

            ServiceProvider = new SimpleServiceProvider(factory._jobService);
        }

        public IServiceProvider ServiceProvider { get; }

        public void Dispose() => _factory.ScopesDisposed++;
    }

    /// <summary>
    /// A minimal provider that resolves the job service and nothing else.
    /// </summary>
    private sealed class SimpleServiceProvider : IServiceProvider
    {
        private readonly RecordingJobService _jobService;

        public SimpleServiceProvider(RecordingJobService jobService)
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
