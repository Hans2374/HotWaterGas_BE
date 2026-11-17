using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using Repos.Models;
using Services.DTOs;
using Services.Interfaces;

namespace Services.Implementations;

/// <summary>
/// Owns the lifecycle of the asynchronous AI description-generation jobs.
/// </summary>
/// <remarks>
/// <para>
/// <b>No upstream call happens here.</b> This service is HTTP-free by
/// construction; the upstream call belongs to the worker. Creating a job
/// writes one row and returns.
/// </para>
/// <para>
/// <b>Every write is a conditional UPDATE.</b> The state-transition methods
/// update the row only when it is still in the expected source status, so a
/// job that somebody else has moved — cancelled, already terminal, or
/// removed with its owner — yields a 0-rows outcome and the caller
/// discards its write. The service never re-inserts a job row and never
/// issues an unconditional update on a job it owns.
/// </para>
/// <para>
/// <b>Every read is owner-scoped.</b> The <c>UserId</c> predicate is part
/// of the query, never a post-filter.
/// </para>
/// <para>
/// <b>Every raw statement uses explicitly typed parameters.</b> EF Core's
/// default mapping for a string property is <c>text</c>, so a bare string
/// parameter would be sent as text and PostgreSQL would reject the write
/// with "column Result is of type jsonb but expression is of type text".
/// The result payload is therefore written through an
/// <see cref="NpgsqlDbType.Jsonb"/> parameter. Every other parameter is
/// typed explicitly too, so a null value is never sent as an untyped
/// <c>DBNull</c> — Npgsql rejects a parameter that carries a value but
/// neither a <c>NpgsqlDbType</c> nor a data type name.
/// </para>
/// </remarks>
public class AiGenerationJobService : IAiGenerationJobService
{
    private readonly HotWaterGasDBContext _dbContext;

    public AiGenerationJobService(HotWaterGasDBContext dbContext)
    {
        _dbContext = dbContext;
    }

    // ---------------------------------------------------------------------
    // Creation
    // ---------------------------------------------------------------------

    /// <inheritdoc />
    public async Task<AiGenerationJobs> CreateJobAsync(
        Guid ownerId,
        AdminAiCreateGenerationJobRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var operationType = NormalizeOperationType(request.OperationType);

        if (!request.SteamAppId.HasValue)
        {
            throw new ApiException(400, "A Steam App ID is required.");
        }

        if (request.SteamAppId.Value < AiLimits.MinSteamAppId ||
            request.SteamAppId.Value > AiLimits.MaxSteamAppId)
        {
            throw new ApiException(400, "The Steam App ID is out of range.");
        }

        string productName;

        if (operationType == AiGenerationJobOperationTypes.Edit)
        {
            if (!request.ProductId.HasValue)
            {
                throw new ApiException(400, "A product is required for an Edit operation.");
            }

            // The product row is the authoritative record for an Edit, so
            // the name is read from it and a client-supplied name is
            // ignored. This is what keeps ProductName NOT NULL satisfiable
            // without trusting the client.
            var product = await _dbContext.Products
                .AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == request.ProductId.Value, cancellationToken);

            if (product is null || product.IsDeleted)
            {
                throw new ApiException(400, "The target product does not exist.");
            }

            productName = product.Name;
        }
        else
        {
            if (request.ProductId.HasValue)
            {
                // The database's one-directional ProductId check would
                // reject this row anyway; rejecting it here produces a
                // clean 400 instead of a constraint violation.
                throw new ApiException(400, "A Create operation must not carry a product.");
            }

            if (string.IsNullOrWhiteSpace(request.ProductName))
            {
                throw new ApiException(400, "A product name is required.");
            }

            if (request.ProductName.Length > AiLimits.MaxProductNameLength)
            {
                throw new ApiException(400, "The product name is too long.");
            }

            productName = request.ProductName.Trim();
        }

        var now = DateTime.UtcNow;

        var job = new AiGenerationJobs
        {
            // The application assigns the UUID, matching every other entity
            // in this codebase.
            Id = Guid.NewGuid(),
            UserId = ownerId,
            OperationType = operationType,
            SteamAppId = request.SteamAppId.Value,
            ProductId = operationType == AiGenerationJobOperationTypes.Edit ? request.ProductId : null,
            ProductName = productName,
            Status = AiGenerationJobStatuses.Queued,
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

        _dbContext.AiGenerationJobs.Add(job);

        // The partial unique index on UserId for the active statuses
        // enforces one active job per Admin. A second concurrent
        // submission raises a unique violation, which the exception
        // middleware maps to HTTP 409. The check therefore lives in the
        // database and is race-free without any application lock.
        await _dbContext.SaveChangesAsync(cancellationToken);

        return job;
    }

    // ---------------------------------------------------------------------
    // Owner-scoped reads
    // ---------------------------------------------------------------------

    /// <inheritdoc />
    public Task<AiGenerationJobs?> GetJobAsync(
        Guid ownerId,
        Guid jobId,
        CancellationToken cancellationToken = default)
    {
        return _dbContext.AiGenerationJobs
            .AsNoTracking()
            .FirstOrDefaultAsync(j => j.Id == jobId && j.UserId == ownerId, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<(AiGenerationJobs? ActiveJob, List<AiGenerationJobs> RecentJobs)> GetOwnerJobsAsync(
        Guid ownerId,
        int recentCount = 10,
        CancellationToken cancellationToken = default)
    {
        if (recentCount < 0)
        {
            recentCount = 0;
        }

        var activeJob = await _dbContext.AiGenerationJobs
            .AsNoTracking()
            .Where(j => j.UserId == ownerId &&
                        (j.Status == AiGenerationJobStatuses.Queued ||
                         j.Status == AiGenerationJobStatuses.Processing))
            .OrderBy(j => j.CreatedAt)
            .ThenBy(j => j.Id)
            .FirstOrDefaultAsync(cancellationToken);

        var recentJobs = await _dbContext.AiGenerationJobs
            .AsNoTracking()
            .Where(j => j.UserId == ownerId)
            .OrderByDescending(j => j.CreatedAt)
            .ThenByDescending(j => j.Id)
            .Take(recentCount)
            .ToListAsync(cancellationToken);

        return (activeJob, recentJobs);
    }

    // ---------------------------------------------------------------------
    // Draft persistence
    // ---------------------------------------------------------------------

    /// <inheritdoc />
    public async Task<AiGenerationJobs?> SaveDraftAsync(
        Guid ownerId,
        Guid jobId,
        string editedDraft,
        CancellationToken cancellationToken = default)
    {
        // A draft may only be edited on a job that completed successfully.
        // The predicate carries the owner, so a draft belonging to another
        // Admin is never touched.
        var affected = await ExecuteAsync(
            """
            UPDATE "AiGenerationJobs"
            SET "EditedDraft" = @p_draft,
                "UpdatedAt" = now()
            WHERE "Id" = @p_id
              AND "UserId" = @p_owner
              AND "Status" = 'Completed'
            """,
            new object[]
            {
                Text("p_draft", editedDraft ?? string.Empty),
                Uuid("p_id", jobId),
                Uuid("p_owner", ownerId),
            },
            cancellationToken);

        if (affected == 0)
        {
            return null;
        }

        return await GetJobAsync(ownerId, jobId, cancellationToken);
    }

    // ---------------------------------------------------------------------
    // Cancellation
    // ---------------------------------------------------------------------

    /// <inheritdoc />
    public async Task<(AiGenerationJobs Job, bool AlreadyCancelled)> RequestCancellationAsync(
        Guid ownerId,
        Guid jobId,
        TimeSpan retention,
        CancellationToken cancellationToken = default)
    {
        var job = await GetJobAsync(ownerId, jobId, cancellationToken);

        if (job is null)
        {
            // A job belonging to another Admin is reported as not found,
            // never as forbidden: a 403 would confirm the job's existence.
            throw new ApiException(404, $"AI generation job with ID '{jobId}' not found.");
        }

        if (job.Status == AiGenerationJobStatuses.Queued)
        {
            // Path A. A queued job — including one waiting for a retry —
            // never occupied the worker slot, so it is cancelled
            // immediately and is terminal on return. The NextAttemptAt
            // reset is belt-and-braces: the status change already removes
            // the row from the claim query's scope.
            var affected = await ExecuteAsync(
                AiGenerationJobSql.CancelQueued,
                new object[]
                {
                    Interval("p_retention", retention),
                    Uuid("p_id", jobId),
                    Uuid("p_owner", ownerId),
                },
                cancellationToken);

            if (affected > 0)
            {
                var cancelled = await GetJobAsync(ownerId, jobId, cancellationToken);
                return (cancelled!, true);
            }

            // The job was claimed between the read and the write. Fall
            // through to Path B's semantics.
        }

        if (job.Status == AiGenerationJobStatuses.Processing)
        {
            // Path B. The upstream request is not aborted and the worker
            // slot is not released. The persisted CancelRequested flag is
            // the durable source of truth; the worker reads it when the
            // outstanding upstream call returns and only then transitions
            // the job to Cancelled.
            await ExecuteAsync(
                """
                UPDATE "AiGenerationJobs"
                SET "CancelRequested" = true,
                    "UpdatedAt" = now()
                WHERE "Id" = @p_id
                  AND "UserId" = @p_owner
                  AND "Status" = 'Processing'
                """,
                new object[]
                {
                    Uuid("p_id", jobId),
                    Uuid("p_owner", ownerId),
                },
                cancellationToken);

            var requested = await GetJobAsync(ownerId, jobId, cancellationToken);
            return (requested!, false);
        }

        throw new ApiException(
            409,
            $"AI generation job with ID '{jobId}' is not cancellable because it is {job.Status}.");
    }

    // ---------------------------------------------------------------------
    // Manual retry
    // ---------------------------------------------------------------------

    /// <inheritdoc />
    public async Task<AiGenerationJobs> RetryJobAsync(
        Guid ownerId,
        Guid jobId,
        CancellationToken cancellationToken = default)
    {
        // The job is loaded with the owner predicate, so a job belonging
        // to another Admin is reported as not found, never as forbidden.
        var original = await GetJobAsync(ownerId, jobId, cancellationToken);

        if (original is null)
        {
            throw new ApiException(404, $"AI generation job with ID '{jobId}' not found.");
        }

        // A manual retry is only meaningful for a job that has finished.
        // An active job is refused rather than duplicated: the Admin's
        // one-active-job slot is already occupied by it, and its outcome
        // is not yet known.
        if (!AiGenerationJobStatuses.IsTerminal(original.Status))
        {
            throw new ApiException(
                409,
                $"AI generation job with ID '{jobId}' cannot be retried because it is {original.Status}.");
        }

        var now = DateTime.UtcNow;

        // A NEW row. The old job is never reset, revived or reactivated:
        // a terminal job must never return to an active state, and its
        // history — its failure code and its Admin-edited draft — must
        // remain readable for the retention period.
        var replacement = new AiGenerationJobs
        {
            Id = Guid.NewGuid(),
            UserId = ownerId,
            OperationType = original.OperationType,
            SteamAppId = original.SteamAppId,
            ProductId = original.ProductId,
            ProductName = original.ProductName,
            Status = AiGenerationJobStatuses.Queued,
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
            ReplacementJobId = original.Id,
        };

        _dbContext.AiGenerationJobs.Add(replacement);

        // The database's partial unique index on UserId for the active
        // statuses enforces one active job per Admin. If the Admin
        // already has an active job — including one created since the
        // original job was loaded — the insert raises a unique violation,
        // which the exception middleware maps to HTTP 409. The check
        // therefore lives in the database and is race-free without any
        // application lock.
        await _dbContext.SaveChangesAsync(cancellationToken);

        return replacement;
    }

    // ---------------------------------------------------------------------
    // Conditional state transitions
    // ---------------------------------------------------------------------

    /// <inheritdoc />
    public async Task<AiGenerationJobs?> MarkProcessingAsync(
        Guid jobId,
        string stage,
        CancellationToken cancellationToken = default)
    {
        // The attempt increment, the StartedAt write and the NextAttemptAt
        // reset are part of the same atomic write as the status change, so
        // the attempt bookkeeping and the status can never disagree.
        //
        // COALESCE("StartedAt", now()) sets StartedAt on the first
        // processing start only; a retry re-claim leaves the original
        // value intact.
        var affected = await ExecuteAsync(
            """
            UPDATE "AiGenerationJobs"
            SET "Status" = 'Processing',
                "Stage" = @p_stage,
                "StartedAt" = COALESCE("StartedAt", now()),
                "AttemptCount" = "AttemptCount" + 1,
                "NextAttemptAt" = NULL,
                "UpdatedAt" = now()
            WHERE "Id" = @p_id
              AND "Status" = 'Queued'
              AND "CancelRequested" = false
            """,
            new object[]
            {
                Text("p_stage", stage),
                Uuid("p_id", jobId),
            },
            cancellationToken);

        if (affected == 0)
        {
            return null;
        }

        return await LoadJobByIdAsync(jobId, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> UpdateProgressAsync(
        Guid jobId,
        string? progressMessage,
        CancellationToken cancellationToken = default)
    {
        // The stage is deliberately NOT written here. It stays
        // "FetchingData" for the whole upstream request, because the
        // stage describes the backend's own activity and the backend
        // holds the entire upstream request in that one stage.
        var affected = await ExecuteAsync(
            """
            UPDATE "AiGenerationJobs"
            SET "ProgressMessage" = @p_progress,
                "UpdatedAt" = now()
            WHERE "Id" = @p_id
              AND "Status" = 'Processing'
            """,
            new object[]
            {
                Text("p_progress", progressMessage),
                Uuid("p_id", jobId),
            },
            cancellationToken);

        return affected > 0;
    }

    /// <inheritdoc />
    public async Task<bool> CompleteAsync(
        Guid jobId,
        string? result,
        string? stage,
        TimeSpan retention,
        CancellationToken cancellationToken = default)
    {
        // This is the late-result guard. A job that was cancelled, that
        // already reached a terminal state, or whose owner was deleted
        // (which removes the row) all produce a 0-rows outcome, and the
        // caller must discard the result.
        //
        // The result is written through an explicitly-typed jsonb
        // parameter. A bare string parameter would be sent as text and
        // PostgreSQL would reject the write.
        var affected = await ExecuteAsync(
            AiGenerationJobSql.Complete,
            new object[]
            {
                Jsonb("p_result", result),
                Text("p_stage", stage),
                Interval("p_retention", retention),
                Uuid("p_id", jobId),
            },
            cancellationToken);

        return affected > 0;
    }

    /// <inheritdoc />
    public async Task<bool> FailAsync(
        Guid jobId,
        string errorCode,
        string? errorMessage,
        string? stage,
        TimeSpan retention,
        CancellationToken cancellationToken = default)
    {
        var affected = await ExecuteAsync(
            AiGenerationJobSql.Fail,
            new object[]
            {
                Text("p_error_code", errorCode),
                Text("p_error_message", errorMessage),
                Text("p_stage", stage),
                Interval("p_retention", retention),
                Uuid("p_id", jobId),
            },
            cancellationToken);

        return affected > 0;
    }

    /// <inheritdoc />
    public async Task<bool> ScheduleRetryAsync(
        Guid jobId,
        DateTime nextAttemptAt,
        string errorCode,
        string? errorMessage,
        string? stage,
        CancellationToken cancellationToken = default)
    {
        // The job stays Queued, never Processing: a job waiting for a
        // retry is active. It still occupies its Admin's one-active-job
        // slot, it still appears in the active endpoint, and the retention
        // sweep must not touch it. CompletedAt and ExpiresAt are
        // deliberately left untouched — writing ExpiresAt here would let
        // the cleanup service delete an active job.
        var affected = await ExecuteAsync(
            AiGenerationJobSql.ScheduleRetry,
            new object[]
            {
                TimestampTz("p_next_attempt_at", nextAttemptAt),
                Text("p_error_code", errorCode),
                Text("p_error_message", errorMessage),
                Text("p_stage", stage),
                Uuid("p_id", jobId),
            },
            cancellationToken);

        return affected > 0;
    }

    /// <inheritdoc />
    public async Task<bool> AcknowledgeCancellationAsync(
        Guid jobId,
        TimeSpan retention,
        CancellationToken cancellationToken = default)
    {
        // Only the worker calls this, and only once the outstanding
        // upstream request has genuinely returned. The global worker slot
        // is released only after this write succeeds.
        var affected = await ExecuteAsync(
            AiGenerationJobSql.AcknowledgeCancellation,
            new object[]
            {
                Interval("p_retention", retention),
                Uuid("p_id", jobId),
            },
            cancellationToken);

        return affected > 0;
    }

    // ---------------------------------------------------------------------
    // The worker's surface
    // ---------------------------------------------------------------------

    /// <inheritdoc />
    public async Task<AiGenerationJobWorkItem?> ClaimNextJobAsync(
        CancellationToken cancellationToken = default)
    {
        // ONE short transaction, TWO statements, and nothing else.
        //
        // The row lock is taken by the SELECT and released by the COMMIT.
        // No inference, no HTTP call and no Steam retrieval happens inside
        // this transaction — the lock must never be held during inference.
        await using var transaction = await _dbContext.Database
            .BeginTransactionAsync(cancellationToken);

        // ── 1. Pick the FIFO head without blocking other claimants ────
        //
        // The locking clause comes AFTER LIMIT in PostgreSQL's SELECT
        // grammar, so the statement reads
        //   ORDER BY ... LIMIT 1 FOR UPDATE SKIP LOCKED
        // and not the unparseable
        //   FOR UPDATE SKIP LOCKED LIMIT 1
        var selected = await _dbContext.Database
            .SqlQueryRaw<Guid>(
                """
                SELECT "Id"
                FROM "AiGenerationJobs"
                WHERE "Status" = 'Queued'
                  AND "CancelRequested" = false
                  AND ("NextAttemptAt" IS NULL OR "NextAttemptAt" <= now())
                ORDER BY "CreatedAt" ASC, "Id" ASC
                LIMIT 1
                FOR UPDATE SKIP LOCKED;
                """)
            .ToListAsync(cancellationToken);

        if (selected.Count == 0)
        {
            // Nothing eligible. The transaction holds no row lock, so
            // rolling back is immediate and uncontended.
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        var jobId = selected[0];

        // ── 2. Claim it conditionally and atomically ───────────────────
        //
        // The WHERE predicate makes the update conditional: it affects one
        // row only if the job is still claimable. A job cancelled between
        // the select and the update yields zero rows, and the worker
        // abandons it.
        var affected = await ExecuteAsync(
            """
            UPDATE "AiGenerationJobs"
            SET "Status" = 'Processing',
                "Stage" = 'FetchingData',
                "StartedAt" = COALESCE("StartedAt", now()),
                "AttemptCount" = "AttemptCount" + 1,
                "NextAttemptAt" = NULL,
                "UpdatedAt" = now()
            WHERE "Id" = @p_id
              AND "Status" = 'Queued'
              AND "CancelRequested" = false;
            """,
            new object[] { Uuid("p_id", jobId) },
            cancellationToken);

        if (affected == 0)
        {
            // The job was cancelled or moved between the select and the
            // update. The lock is released; the worker abandons it and
            // tries the next one.
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        // ── 3. Commit immediately ──────────────────────────────────────
        //
        // The row lock is released here, BEFORE any upstream work begins.
        await transaction.CommitAsync(cancellationToken);

        // The read happens AFTER the commit, in a separate short
        // statement. It is deliberately not inside the transaction: the
        // transaction's job is the atomic claim, and nothing else.
        return await GetJobForWorkerAsync(jobId, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<int> ReconcileInterruptedJobsAsync(
        TimeSpan retention,
        CancellationToken cancellationToken = default)
    {
        // One statement, one predicate. Only the "Processing" rows are
        // touched, so a queued job — including one waiting for a retry —
        // is left exactly as it was.
        //
        // The stage is deliberately NOT written: a terminal job retains its
        // last stage.
        return await ExecuteAsync(
            AiGenerationJobSql.ReconcileInterrupted,
            new object[]
            {
                Text("p_error_message", AiGenerationJobSql.InterruptedByRestartMessage),
                Interval("p_retention", retention),
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<AiGenerationJobWorkItem?> GetJobForWorkerAsync(
        Guid jobId,
        CancellationToken cancellationToken = default)
    {
        return _dbContext.AiGenerationJobs
            .AsNoTracking()
            .Where(j => j.Id == jobId)
            .Select(j => new AiGenerationJobWorkItem
            {
                JobId = j.Id,
                OwnerId = j.UserId,
                OperationType = j.OperationType,
                SteamAppId = j.SteamAppId,
                ProductId = j.ProductId,
                ProductName = j.ProductName,
                Status = j.Status,
                Stage = j.Stage,
                ProgressMessage = j.ProgressMessage,
                AttemptCount = j.AttemptCount,
                CancelRequested = j.CancelRequested,
                UpdatedAt = j.UpdatedAt,
                CompletedAt = j.CompletedAt,
                ErrorCode = j.ErrorCode,
            })
            .FirstOrDefaultAsync(cancellationToken);
    }

    // ---------------------------------------------------------------------
    // Retention
    // ---------------------------------------------------------------------

    /// <inheritdoc />
    public async Task<IReadOnlyList<AiGenerationJobCleanupCandidate>> SelectCleanupCandidatesAsync(
        DateTime nowUtc,
        int batchSize,
        CancellationToken cancellationToken = default)
    {
        // ── Safety boundary 1 — the candidate query ──────────────────
        //
        // The complete eligibility predicate is applied here, in the
        // database:
        //
        //   * the status must be terminal ('Completed', 'Failed' or
        //     'Cancelled'), so a 'Queued' or 'Processing' job is
        //     excluded by the status list itself;
        //   * the deadline must exist and must have passed, so a terminal
        //     job whose expiry was never written is retained;
        //   * the retry schedule must be null, so a job that is still
        //     waiting for a scheduled retry is retained even if a stale
        //     'ExpiresAt' somehow survived on it.
        //
        // The projection is minimal on purpose. The result payload, the
        // draft and the error message are never loaded, so the sweep's
        // memory footprint is bounded by the candidate count and not by
        // the size of the content being deleted.
        var now = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);

        return await _dbContext.AiGenerationJobs
            .AsNoTracking()
            .Where(j =>
                (j.Status == AiGenerationJobStatuses.Completed
                    || j.Status == AiGenerationJobStatuses.Failed
                    || j.Status == AiGenerationJobStatuses.Cancelled)
                && j.ExpiresAt != null
                && j.ExpiresAt <= now
                && j.NextAttemptAt == null)
            .OrderBy(j => j.ExpiresAt)
            .Select(j => new AiGenerationJobCleanupCandidate
            {
                JobId = j.Id,
                Status = j.Status,
                ExpiresAt = j.ExpiresAt,
                NextAttemptAt = j.NextAttemptAt,
            })
            .Take(batchSize)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> DeleteExpiredJobAsync(
        Guid jobId,
        DateTime nowUtc,
        CancellationToken cancellationToken = default)
    {
        // ── Safety boundary 3 — the conditional delete ─────────────────
        //
        // The predicate is asserted AGAIN, here, at the storage layer.
        // This is what makes the sweep safe under a concurrent state
        // change: if the row's status, its deadline or its retry schedule
        // changed between the candidate selection and this statement, the
        // WHERE clause no longer matches and the statement affects ZERO
        // rows. The row survives.
        //
        // The statement is a single-row delete, so the sweep removes only
        // the rows it explicitly named and re-asserted.
        var now = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);

        var affected = await ExecuteAsync(
            AiGenerationJobSql.CleanupDeleteOne,
            new object[]
            {
                Uuid("p_id", jobId),
                TimestampTz("p_now_utc", now),
            },
            cancellationToken);

        return affected > 0;
    }

    /// <inheritdoc />
    public async Task<int> DeleteExpiredAsync(CancellationToken cancellationToken = default)
    {
        // The single-statement form of the sweep.
        //
        // It carries the COMPLETE eligibility predicate — the terminal
        // status list, the non-null and passed deadline, and the null
        // retry schedule — so it is safe on its own and it deletes an
        // active or retryable job never.
        //
        // The hosted cleanup service does NOT use this form. It uses the
        // batched form (SelectCleanupCandidatesAsync +
        // DeleteExpiredJobAsync), which additionally asserts the
        // predicate at the in-memory boundary and re-asserts it in the
        // delete statement itself, so a concurrent state change cannot
        // remove a row that has just become active again.
        return await ExecuteAsync(
            """
            DELETE FROM "AiGenerationJobs"
            WHERE "ExpiresAt" IS NOT NULL
              AND "ExpiresAt" < now()
              AND "Status" IN ('Completed', 'Failed', 'Cancelled')
              AND "NextAttemptAt" IS NULL
            """,
            Array.Empty<object>(),
            cancellationToken);
    }

    // ---------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------

    /// <summary>
    /// Executes a raw statement with explicitly typed Npgsql parameters.
    /// </summary>
    private Task<int> ExecuteAsync(string sql, object[] parameters, CancellationToken cancellationToken)
    {
        return _dbContext.Database.ExecuteSqlRawAsync(sql, parameters, cancellationToken);
    }

    /// <summary>
    /// Builds a UUID parameter.
    /// </summary>
    private static NpgsqlParameter Uuid(string name, Guid value)
    {
        return new NpgsqlParameter(name, NpgsqlDbType.Uuid) { Value = value };
    }

    /// <summary>
    /// Builds a text parameter. A null value is sent as a typed null
    /// rather than an untyped <c>DBNull</c>.
    /// </summary>
    private static NpgsqlParameter Text(string name, string? value)
    {
        return new NpgsqlParameter(name, NpgsqlDbType.Text)
        {
            Value = value is null ? DBNull.Value : value,
        };
    }

    /// <summary>
    /// Builds a jsonb parameter. The type is explicit because EF Core's
    /// default mapping for a string is text, and PostgreSQL rejects a
    /// text value written into a jsonb column.
    /// </summary>
    private static NpgsqlParameter Jsonb(string name, string? value)
    {
        return new NpgsqlParameter(name, NpgsqlDbType.Jsonb)
        {
            Value = value is null ? DBNull.Value : value,
        };
    }

    /// <summary>
    /// Builds an interval parameter for a retention window.
    /// </summary>
    private static NpgsqlParameter Interval(string name, TimeSpan value)
    {
        return new NpgsqlParameter(name, NpgsqlDbType.Interval) { Value = value };
    }

    /// <summary>
    /// Builds a timestamp-with-time-zone parameter.
    /// </summary>
    private static NpgsqlParameter TimestampTz(string name, DateTime value)
    {
        return new NpgsqlParameter(name, NpgsqlDbType.TimestampTz) { Value = value };
    }

    /// <summary>
    /// Loads a job by its identifier without an owner predicate. Used only
    /// after a worker-side conditional write, where the write itself was
    /// the ownership check.
    /// </summary>
    private Task<AiGenerationJobs?> LoadJobByIdAsync(Guid jobId, CancellationToken cancellationToken)
    {
        return _dbContext.AiGenerationJobs
            .AsNoTracking()
            .FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken);
    }

    /// <summary>
    /// Normalises and validates the operation type.
    /// </summary>
    private static string NormalizeOperationType(string? operationType)
    {
        if (string.IsNullOrWhiteSpace(operationType))
        {
            return AiGenerationJobOperationTypes.Create;
        }

        var trimmed = operationType.Trim();

        if (string.Equals(trimmed, AiGenerationJobOperationTypes.Create, StringComparison.OrdinalIgnoreCase))
        {
            return AiGenerationJobOperationTypes.Create;
        }

        if (string.Equals(trimmed, AiGenerationJobOperationTypes.Edit, StringComparison.OrdinalIgnoreCase))
        {
            return AiGenerationJobOperationTypes.Edit;
        }

        throw new ApiException(400, "The operation type must be either 'Create' or 'Edit'.");
    }
}
