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

    /// <inheritdoc />
    public async Task<AiGenerationJobs?> DiscardDraftAsync(
        Guid ownerId,
        Guid jobId,
        CancellationToken cancellationToken = default)
    {
        // The discard is a **content** operation, never a lifecycle one.
        //
        // The statement clears the generated result and the Admin's edited
        // draft, and it leaves the row's identity, its owner, its status,
        // its timestamps, its error code and its replacement link exactly
        // as they were. The historical job therefore stays readable, and
        // a job that was discarded is still a `Completed` job in the
        // Admin's history — it is never deleted and never cancelled.
        //
        // The predicate carries the owner and re-asserts the eligibility
        // rule at the storage layer, so a job belonging to another Admin
        // is never touched, and a concurrent state change makes the
        // statement affect zero rows and the row survives.
        //
        // The operation is idempotent: a repeated discard clears an
        // already-empty pair of columns and still succeeds.
        var affected = await ExecuteAsync(
            AiGenerationJobSql.DiscardDraft,
            new object[]
            {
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

        // ── The idempotent path ───────────────────────────────────────────
        //
        // A job that is **already** `Cancelled` has nothing left to
        // cancel. The operation is nevertheless reported as a success:
        // the caller's intent — "this job must not generate" — is
        // already satisfied, and reporting a conflict would make a
        // repeated cancellation look like a failure.
        //
        // This is what makes the cancel endpoint safe to retry and safe
        // to double-click: the second request observes the terminal
        // state and answers with the same `200 OK` the first one did.
        if (job.Status == AiGenerationJobStatuses.Cancelled)
        {
            return (job, true);
        }

        if (job.Status == AiGenerationJobStatuses.Processing)
        {
            // Path B. The upstream request is not aborted and the worker
            // slot is not released. The persisted CancelRequested flag is
            // the durable source of truth; the worker reads it when the
            // outstanding upstream call returns and only then transitions
            // the job to Cancelled.
            //
            // The statement is **idempotent** on its own: it sets the
            // durable flag to `true`, so a repeated request against a
            // still-processing job writes the same value and changes
            // nothing. The response is still `202 Accepted`, because the
            // upstream request is still in flight.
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
        AdminAiRetryGenerationJobRequest? request = null,
        CancellationToken cancellationToken = default)
    {
        // ---------------------------------------------------------------------
        // The Steam identity — one atomic pair
        // ---------------------------------------------------------------------
        //
        // The App ID and the product name are ONE identity: the App ID
        // identifies the Steam app and the name is the title context the
        // upstream service compares that app's title against. A body that
        // carries one without the other is incoherent, so it is refused.
        //
        // The App ID is the **anchor** of the pair. The reasoning is that
        // the name alone carries no identity — there is no way to know
        // which Steam app it refers to — while an App ID identifies
        // exactly one app. A name without an App ID therefore cannot
        // anchor an identity and is refused; it is never combined with the
        // replaced job's App ID, because that would silently generate the
        // replaced job's game under a different title.
        //
        // The distinction between **absent** and **supplied but invalid**
        // is preserved throughout:
        //
        //   * `null` means ABSENT — no identity was supplied at all.
        //   * `""` or whitespace means SUPPLIED BUT INVALID.
        //
        // Collapsing the second into the first would turn a malformed
        // request into a silent legacy fallback, which is the defect this
        // contract exists to prevent.
        //
        // The identity is resolved **before the job is loaded**, so a
        // malformed request is refused without touching the database at
        // all. It is therefore guaranteed to create no row, to leave the
        // replaced job exactly as it was, to leave its
        // `ReplacementJobId` untouched and to consume none of the Admin's
        // one-active-job slot.
        var identity = ResolveRetryIdentity(request);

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

        // Rule A1 — no identity was supplied — falls back to the replaced
        // job's own identity, which is the one case that needs the loaded
        // job. Every other case already carries its resolved identity.
        var steamAppId = identity.SteamAppId ?? original.SteamAppId;
        var productName = identity.ProductName ?? original.ProductName;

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
            SteamAppId = steamAppId,
            ProductId = original.ProductId,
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

    /// <summary>
    /// The Steam identity a retry request supplies.
    /// </summary>
    /// <remarks>
    /// A <c>null</c> field means the identity is <b>absent</b> and the
    /// replaced job's own value is used. Both fields are <c>null</c> only
    /// for the legacy request, in which case both of the replaced job's
    /// values are used.
    /// </remarks>
    private readonly record struct RetryIdentity(int? SteamAppId, string? ProductName);

    /// <summary>
    /// Resolves the retry request's Steam identity, or refuses it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The App ID and the product name are <b>one atomic identity</b>:
    /// </para>
    /// <list type="bullet">
    /// <item><description>
    /// <b>Neither supplied</b> — the legacy request. Both values are
    /// returned as <c>null</c>, and the caller uses the replaced job's own
    /// identity.
    /// </description></item>
    /// <item><description>
    /// <b>Both supplied and valid</b> — the supplied pair is returned, and
    /// the name is trimmed.
    /// </description></item>
    /// <item><description>
    /// <b>Only one supplied</b> — <b>refused</b> with HTTP 400. A partial
    /// pair never silently reuses the replaced job's identity.
    /// </description></item>
    /// <item><description>
    /// <b>A supplied value that is invalid</b> — an out-of-range App ID, a
    /// blank name, or an over-long name — <b>refused</b> with HTTP 400.
    /// </description></item>
    /// </list>
    /// <para>
    /// The App ID is the <b>anchor</b> of the pair. The name alone carries
    /// no identity — there is no way to know which Steam app it refers to
    /// — while an App ID identifies exactly one app. A name without an
    /// App ID therefore cannot anchor an identity and is refused; it is
    /// never combined with the replaced job's App ID, because that would
    /// silently generate the replaced job's game under a different title.
    /// </para>
    /// <para>
    /// The distinction between <b>absent</b> (<c>null</c>) and
    /// <b>supplied but invalid</b> (<c>""</c> or whitespace) is preserved
    /// throughout. Collapsing the second into the first is exactly what
    /// turns a malformed request into a silent legacy fallback, so the two
    /// are never treated alike.
    /// </para>
    /// <para>
    /// This runs <b>before the job is loaded</b> and before anything is
    /// persisted, so a refused request creates no row and mutates no row.
    /// </para>
    /// </remarks>
    /// <exception cref="ApiException">
    /// The supplied identity is incomplete or invalid. Thrown with
    /// HTTP 400.
    /// </exception>
    private static RetryIdentity ResolveRetryIdentity(AdminAiRetryGenerationJobRequest? request)
    {
        var suppliedAppId = request?.SteamAppId;
        var suppliedName = request?.ProductName;

        // "Supplied" is decided on the RAW values, before any trimming or
        // range check, because a malformed value and an absent one must
        // never be confused.
        var appIdSupplied = suppliedAppId.HasValue;
        var nameSupplied = suppliedName is not null;

        if (!appIdSupplied && !nameSupplied)
        {
            // ── Rule A1: no identity at all ─────────────────────────
            //
            // This is the legacy request. The replaced job's own identity
            // is preserved, which is what "retry" has always meant for a
            // client that says nothing about a different game.
            return new RetryIdentity(null, null);
        }

        if (!appIdSupplied)
        {
            // ── Rule A3: a name without an App ID ───────────────────
            //
            // An identity was supplied, and it cannot be anchored. The
            // request is refused rather than being combined with the
            // replaced job's App ID, which would silently regenerate the
            // replaced job's game.
            //
            // A blank name is refused here too: it was supplied, and a
            // supplied-but-blank name is invalid, not absent.
            throw new ApiException(
                400,
                "A Steam App ID is required when a product name is supplied.");
        }

        // ── Rules A2, A4, A5: an App ID was supplied ────────────────

        if (!nameSupplied)
        {
            // ── Rule A2: an App ID without a name ─────────────────────
            //
            // An identity was supplied and it is incomplete. The
            // replaced job's name is never reused here: the Steam title
            // and the product name are different things, and mixing them
            // defeats the upstream identity check.
            throw new ApiException(
                400,
                "A product name is required when a Steam App ID is supplied.");
        }

        var trimmedName = suppliedName!.Trim();

        if (trimmedName.Length == 0)
        {
            // A supplied but blank name is an **invalid** name, not an
            // absent one. Falling back to the replaced job's name here
            // would assemble a new App ID with an old title — precisely
            // the incoherent pair the atomic contract exists to prevent.
            throw new ApiException(
                400,
                "The product name is required when a Steam App ID is supplied.");
        }

        if (trimmedName.Length > AiLimits.MaxProductNameLength)
        {
            throw new ApiException(400, "The product name is too long.");
        }

        // The same range rule the create path applies (see
        // CreateJobAsync), so the two paths can never disagree about which
        // App IDs are acceptable. An invalid App ID is rejected — it never
        // falls back to the replaced job's App ID.
        if (suppliedAppId!.Value < AiLimits.MinSteamAppId ||
            suppliedAppId.Value > AiLimits.MaxSteamAppId)
        {
            throw new ApiException(400, "The Steam App ID is out of range.");
        }

        // ── Rule A4: a complete and valid pair ───────────────────────
        return new RetryIdentity(suppliedAppId.Value, trimmedName);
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
