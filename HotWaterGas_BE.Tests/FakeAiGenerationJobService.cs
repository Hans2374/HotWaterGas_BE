using Repos.Models;
using Services.DTOs;
using Services.Interfaces;

namespace HotWaterGas_BE.Tests;

/// <summary>
/// A recording stand-in for <see cref="IAiGenerationJobService"/>.
/// </summary>
/// <remarks>
/// It never touches a database. It records what it was asked to do and
/// returns whatever the test staged, so a test can assert the exact
/// owner-scoped call the controller made, the response it produced, and
/// the fact that no upstream service was ever reached.
/// </remarks>
public sealed class FakeAiGenerationJobService : IAiGenerationJobService
{
    /// <summary>The owner ids the controller passed to each call.</summary>
    public List<Guid> OwnerIds { get; } = new();

    /// <summary>The job ids the controller passed to each call.</summary>
    public List<Guid> JobIds { get; } = new();

    /// <summary>The retention windows the controller passed to each call.</summary>
    public List<TimeSpan> Retentions { get; } = new();

    /// <summary>The creation requests the controller passed.</summary>
    public List<AdminAiCreateGenerationJobRequest> CreateRequests { get; } = new();

    /// <summary>The retry requests the controller passed.</summary>
    public List<AdminAiRetryGenerationJobRequest?> RetryRequests { get; } = new();

    /// <summary>The drafts the controller asked to persist.</summary>
    public List<string> Drafts { get; } = new();

    /// <summary>The job ids the controller asked to discard the draft of.</summary>
    public List<Guid> Discards { get; } = new();

    /// <summary>The cancellation tokens the controller forwarded.</summary>
    public List<CancellationToken> CancellationTokens { get; } = new();

    /// <summary>The job returned by <see cref="CreateJobAsync"/>.</summary>
    public AiGenerationJobs? JobToCreate { get; set; }

    /// <summary>The job returned by <see cref="GetJobAsync"/>.</summary>
    public AiGenerationJobs? JobToGet { get; set; }

    /// <summary>The active job returned by <see cref="GetOwnerJobsAsync"/>.</summary>
    public AiGenerationJobs? ActiveJobToReturn { get; set; }

    /// <summary>The recent jobs returned by <see cref="GetOwnerJobsAsync"/>.</summary>
    public List<AiGenerationJobs> RecentJobsToReturn { get; } = new();

    /// <summary>The job returned by <see cref="SaveDraftAsync"/>.</summary>
    public AiGenerationJobs? JobToSaveDraft { get; set; }

    /// <summary>The job returned by <see cref="DiscardDraftAsync"/>.</summary>
    public AiGenerationJobs? JobToDiscardDraft { get; set; }

    /// <summary>The outcome of <see cref="RequestCancellationAsync"/>.</summary>
    public (AiGenerationJobs Job, bool AlreadyCancelled)? CancellationToReturn { get; set; }

    /// <summary>The job returned by <see cref="RetryJobAsync"/>.</summary>
    public AiGenerationJobs? JobToRetry { get; set; }

    /// <summary>When set, every method throws this instead of returning.</summary>
    public Exception? ExceptionToThrow { get; set; }

    // ---------------------------------------------------------------------
    // The API surface the controller uses
    // ---------------------------------------------------------------------

    public Task<AiGenerationJobs> CreateJobAsync(
        Guid ownerId,
        AdminAiCreateGenerationJobRequest request,
        CancellationToken cancellationToken = default)
    {
        OwnerIds.Add(ownerId);
        CreateRequests.Add(request);
        CancellationTokens.Add(cancellationToken);

        ThrowIfConfigured();

        return Task.FromResult(JobToCreate ?? NewJob(ownerId));
    }

    public Task<AiGenerationJobs?> GetJobAsync(
        Guid ownerId,
        Guid jobId,
        CancellationToken cancellationToken = default)
    {
        OwnerIds.Add(ownerId);
        JobIds.Add(jobId);
        CancellationTokens.Add(cancellationToken);

        ThrowIfConfigured();

        return Task.FromResult(JobToGet);
    }

    public Task<(AiGenerationJobs? ActiveJob, List<AiGenerationJobs> RecentJobs)> GetOwnerJobsAsync(
        Guid ownerId,
        int recentCount = 10,
        CancellationToken cancellationToken = default)
    {
        OwnerIds.Add(ownerId);
        CancellationTokens.Add(cancellationToken);

        ThrowIfConfigured();

        return Task.FromResult((ActiveJobToReturn, RecentJobsToReturn));
    }

    public Task<AiGenerationJobs?> SaveDraftAsync(
        Guid ownerId,
        Guid jobId,
        string editedDraft,
        CancellationToken cancellationToken = default)
    {
        OwnerIds.Add(ownerId);
        JobIds.Add(jobId);
        Drafts.Add(editedDraft);
        CancellationTokens.Add(cancellationToken);

        ThrowIfConfigured();

        return Task.FromResult(JobToSaveDraft);
    }

    public Task<AiGenerationJobs?> DiscardDraftAsync(
        Guid ownerId,
        Guid jobId,
        CancellationToken cancellationToken = default)
    {
        OwnerIds.Add(ownerId);
        JobIds.Add(jobId);
        Discards.Add(jobId);
        CancellationTokens.Add(cancellationToken);

        ThrowIfConfigured();

        return Task.FromResult(JobToDiscardDraft);
    }

    public Task<(AiGenerationJobs Job, bool AlreadyCancelled)> RequestCancellationAsync(
        Guid ownerId,
        Guid jobId,
        TimeSpan retention,
        CancellationToken cancellationToken = default)
    {
        OwnerIds.Add(ownerId);
        JobIds.Add(jobId);
        Retentions.Add(retention);
        CancellationTokens.Add(cancellationToken);

        ThrowIfConfigured();

        return Task.FromResult(
            CancellationToReturn ?? (NewJob(ownerId), false));
    }

    public Task<AiGenerationJobs> RetryJobAsync(
        Guid ownerId,
        Guid jobId,
        AdminAiRetryGenerationJobRequest? request = null,
        CancellationToken cancellationToken = default)
    {
        OwnerIds.Add(ownerId);
        JobIds.Add(jobId);
        RetryRequests.Add(request);
        CancellationTokens.Add(cancellationToken);

        ThrowIfConfigured();

        return Task.FromResult(JobToRetry ?? NewJob(ownerId));
    }

    // ---------------------------------------------------------------------
    // The worker-side surface the controller never touches
    // ---------------------------------------------------------------------

    public Task<AiGenerationJobs?> MarkProcessingAsync(
        Guid jobId, string stage, CancellationToken cancellationToken = default) =>
        Task.FromResult<AiGenerationJobs?>(null);

    public Task<bool> UpdateProgressAsync(
        Guid jobId, string? progressMessage, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    public Task<bool> CompleteAsync(
        Guid jobId, string? result, string? stage, TimeSpan retention, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    public Task<bool> FailAsync(
        Guid jobId, string errorCode, string? errorMessage, string? stage, TimeSpan retention, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    public Task<bool> ScheduleRetryAsync(
        Guid jobId, DateTime nextAttemptAt, string errorCode, string? errorMessage, string? stage, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    public Task<bool> AcknowledgeCancellationAsync(
        Guid jobId, TimeSpan retention, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    public Task<int> DeleteExpiredAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(0);

    public Task<IReadOnlyList<AiGenerationJobCleanupCandidate>> SelectCleanupCandidatesAsync(
        DateTime nowUtc, int batchSize, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<AiGenerationJobCleanupCandidate>>(
            Array.Empty<AiGenerationJobCleanupCandidate>());

    public Task<bool> DeleteExpiredJobAsync(
        Guid jobId, DateTime nowUtc, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    // ---------------------------------------------------------------------
    // The worker's own surface (S4)
    // ---------------------------------------------------------------------

    /// <summary>The job returned by <see cref="ClaimNextJobAsync"/>.</summary>
    public AiGenerationJobWorkItem? JobToClaim { get; set; }

    /// <summary>The job returned by <see cref="GetJobForWorkerAsync"/>.</summary>
    public AiGenerationJobWorkItem? JobForWorker { get; set; }

    /// <summary>The number of rows the reconciliation reports.</summary>
    public int ReconciliationCount { get; set; }

    /// <summary>How many times the claim was attempted.</summary>
    public int ClaimCallCount { get; private set; }

    /// <summary>How many times the reconciliation was attempted.</summary>
    public int ReconciliationCallCount { get; private set; }

    /// <summary>The order in which the worker-side methods were called.</summary>
    public List<string> CallOrder { get; } = new();

    public Task<AiGenerationJobWorkItem?> ClaimNextJobAsync(CancellationToken cancellationToken = default)
    {
        ClaimCallCount++;
        CallOrder.Add(nameof(ClaimNextJobAsync));

        ThrowIfConfigured();

        return Task.FromResult(JobToClaim);
    }

    public Task<int> ReconcileInterruptedJobsAsync(
        TimeSpan retention, CancellationToken cancellationToken = default)
    {
        ReconciliationCallCount++;
        CallOrder.Add(nameof(ReconcileInterruptedJobsAsync));

        ThrowIfConfigured();

        return Task.FromResult(ReconciliationCount);
    }

    public Task<AiGenerationJobWorkItem?> GetJobForWorkerAsync(
        Guid jobId, CancellationToken cancellationToken = default)
    {
        CallOrder.Add(nameof(GetJobForWorkerAsync));

        ThrowIfConfigured();

        return Task.FromResult(JobForWorker);
    }

    // ---------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------

    /// <summary>
    /// Builds a plausible job row for the given owner.
    /// </summary>
    public static AiGenerationJobs NewJob(Guid ownerId, string status = AiGenerationJobStatuses.Queued)
    {
        var now = DateTime.UtcNow;

        return new AiGenerationJobs
        {
            Id = Guid.NewGuid(),
            UserId = ownerId,
            OperationType = AiGenerationJobOperationTypes.Create,
            SteamAppId = 440,
            ProductId = null,
            ProductName = "Aurora's Echo",
            Status = status,
            Stage = null,
            ProgressMessage = null,
            AttemptCount = 0,
            CancelRequested = false,
            CreatedAt = now,
            StartedAt = null,
            UpdatedAt = now,
            CompletedAt = null,
            NextAttemptAt = null,
            ExpiresAt = null,
            ErrorCode = null,
            ErrorMessage = null,
            Result = null,
            EditedDraft = null,
            ReplacementJobId = null,
        };
    }

    private void ThrowIfConfigured()
    {
        if (ExceptionToThrow is not null)
        {
            throw ExceptionToThrow;
        }
    }
}
