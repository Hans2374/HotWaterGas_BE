using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Options;
using Services.DTOs;
using Services.Implementations;
using Services.Interfaces;

namespace HotWaterGas_BE.Controllers;

/// <summary>
/// The admin-facing REST API for the asynchronous AI description-generation
/// jobs.
/// </summary>
/// <remarks>
/// <para>
/// <b>Route prefix:</b> <c>api/admin/ai-generation-jobs</c>. It follows the
/// existing admin convention (<c>api/admin/products/...</c>) while keeping
/// the job resource separate from products.
/// </para>
/// <para>
/// <b>No upstream call happens in any HTTP request path.</b> The create and
/// retry endpoints write a row and return immediately. The upstream
/// generation is performed by the background worker in a later stage. This
/// controller therefore injects only
/// <see cref="IAiGenerationJobService"/> — never
/// <see cref="IProductAiDescriptionGenerator"/> and never
/// <see cref="IAdminProductService"/> — so it is structurally incapable of
/// performing generation inline.
/// </para>
/// <para>
/// <b>Every data operation is owner-scoped.</b> The <c>UserId</c> predicate
/// is part of the query in the service, never a post-filter. A job
/// belonging to another Admin is reported as <b>404 Not Found</b>, not
/// 403: a 403 would confirm the job's existence to a non-owner, which is
/// an information leak.
/// </para>
/// <para>
/// <b>The feature switch is subordinate.</b> New job creation and manual
/// retry — the two operations that create a job — are gated by
/// <see cref="AiGenerationJobOptions.EffectiveJobEnabled"/>, which is the
/// conjunction of the shared master switch and the job switch. The reads,
/// the draft persistence, the draft discard and the cancellation stay
/// available even when job processing is disabled, so an Admin can always
/// inspect and control what already exists.
/// </para>
/// <para>
/// <b>Nothing sensitive is exposed.</b> No response carries an internal
/// token, an upstream URL, a raw provider response, an exception detail
/// or a credential. The job's error code and error message come from the
/// safe, sanitised vocabularies.
/// </para>
/// </remarks>
[ApiController]
[Route("api/admin/ai-generation-jobs")]
[Authorize(Roles = "Admin")]
public class AdminAiGenerationJobsController : ControllerBase
{
    /// <summary>
    /// How many recent jobs the "active" endpoint returns alongside the
    /// active job.
    /// </summary>
    private const int RecentJobCount = 10;

    /// <summary>
    /// The name of the serialized <c>jsonb</c> payload's schema version
    /// property. The persisted result is the upstream translation
    /// response.
    /// </summary>
    private static readonly JsonSerializerOptions ResultJsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    private readonly IAiGenerationJobService _jobService;
    private readonly ICurrentUserService _currentUserService;
    private readonly AiGenerationJobOptions _jobOptions;
    private readonly ILogger<AdminAiGenerationJobsController> _logger;

    public AdminAiGenerationJobsController(
        IAiGenerationJobService jobService,
        ICurrentUserService currentUserService,
        IOptions<AiGenerationJobOptions> jobOptions,
        ILogger<AdminAiGenerationJobsController> logger)
    {
        _jobService = jobService;
        _currentUserService = currentUserService;
        _jobOptions = jobOptions?.Value ?? new AiGenerationJobOptions();
        _logger = logger;
    }

    // ---------------------------------------------------------------------
    // POST — create a job
    // ---------------------------------------------------------------------

    /// <summary>
    /// Create an AI generation job.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The endpoint writes one row and returns <c>201 Created</c>
    /// immediately. <b>No upstream call happens here.</b>
    /// </para>
    /// <para>
    /// The response is <c>503 Service Unavailable</c> when the effective
    /// job switch is off. The switch is the conjunction of the shared
    /// master switch and the job switch, so the job switch alone can
    /// never enable creation while the master is disabled.
    /// </para>
    /// <para>
    /// For an <c>Edit</c> job the product name is read from the product
    /// row by the service, and a client-supplied name is not trusted. The
    /// product is only read; it is never written to.
    /// </para>
    /// </remarks>
    [HttpPost]
    [ProducesResponseType(typeof(AiGenerationJobResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> CreateJob(
        [FromBody] AdminAiCreateGenerationJobRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            return BadRequest(new { message = "Request body is required." });
        }

        // The effective switch is checked before anything else, so a
        // disabled feature returns a controlled response without doing
        // any work at all.
        if (!_jobOptions.EffectiveJobEnabled)
        {
            _logger.LogInformation(
                "[AdminAiJobs.CreateJob] Skipped: job processing is disabled.");
            return StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                new { message = AiErrorMessages.FeatureDisabled });
        }

        var ownerId = ResolveOwnerId();
        if (ownerId is null)
        {
            return Unauthorized(new { message = "Unable to identify admin user." });
        }

        // The service raises ApiException for every documented failure
        // mode — an invalid request (400), a missing product (400) — and
        // the global middleware converts it into the JSON response with
        // the status the service chose.
        var job = await _jobService.CreateJobAsync(ownerId.Value, request, cancellationToken);

        _logger.LogInformation(
            "[AdminAiJobs.CreateJob] Created. JobId={JobId} OperationType={OperationType} SteamAppId={SteamAppId}",
            job.Id, job.OperationType, job.SteamAppId);

        return CreatedAtAction(
            nameof(GetJob),
            new { id = job.Id },
            ToResponse(job));
    }

    // ---------------------------------------------------------------------
    // GET — the Admin's active and recent jobs
    // ---------------------------------------------------------------------

    /// <summary>
    /// Get the Admin's active job and their most recent jobs.
    /// </summary>
    /// <remarks>
    /// This is the restore-after-refresh endpoint. The frontend calls it
    /// on load and after a reconnect to rebuild its view from the server,
    /// rather than trusting anything the notification channel carried.
    /// </remarks>
    [HttpGet("active")]
    [ProducesResponseType(typeof(AdminAiGenerationJobListResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> GetActiveJobs(CancellationToken cancellationToken = default)
    {
        var ownerId = ResolveOwnerId();
        if (ownerId is null)
        {
            return Unauthorized(new { message = "Unable to identify admin user." });
        }

        var (activeJob, recentJobs) = await _jobService.GetOwnerJobsAsync(
            ownerId.Value,
            RecentJobCount,
            cancellationToken);

        return Ok(new AdminAiGenerationJobListResponse
        {
            ActiveJob = activeJob is null ? null : ToResponse(activeJob),
            Jobs = recentJobs.Select(ToResponse).ToList(),
        });
    }

    // ---------------------------------------------------------------------
    // GET — one job
    // ---------------------------------------------------------------------

    /// <summary>
    /// Get one job, including its persisted draft.
    /// </summary>
    /// <remarks>
    /// The response is <c>404 Not Found</c> when the job does not exist
    /// <b>or</b> when it belongs to another Admin. The two cases are
    /// deliberately indistinguishable.
    /// </remarks>
    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(AiGenerationJobResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetJob(
        [FromRoute] Guid id,
        CancellationToken cancellationToken = default)
    {
        var ownerId = ResolveOwnerId();
        if (ownerId is null)
        {
            return Unauthorized(new { message = "Unable to identify admin user." });
        }

        var job = await _jobService.GetJobAsync(ownerId.Value, id, cancellationToken);

        if (job is null)
        {
            // Not found, OR not owned by this Admin. Both are reported
            // identically: a 403 would confirm the job's existence to a
            // non-owner.
            return NotFound(new { message = $"AI generation job with ID '{id}' not found." });
        }

        return Ok(ToResponse(job));
    }

    // ---------------------------------------------------------------------
    // PUT — persist the edited draft
    // ---------------------------------------------------------------------

    /// <summary>
    /// Persist the Admin's edited draft on a job.
    /// </summary>
    /// <remarks>
    /// A draft may only be edited on a job that completed successfully.
    /// The response is <c>409 Conflict</c> when the job is not eligible
    /// for draft persistence — it is still running, or it failed, or it
    /// was cancelled.
    /// </remarks>
    [HttpPut("{id:guid}/draft")]
    [ProducesResponseType(typeof(AiGenerationJobResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> SaveDraft(
        [FromRoute] Guid id,
        [FromBody] AdminAiUpdateGenerationJobDraftRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            return BadRequest(new { message = "Request body is required." });
        }

        var ownerId = ResolveOwnerId();
        if (ownerId is null)
        {
            return Unauthorized(new { message = "Unable to identify admin user." });
        }

        var updated = await _jobService.SaveDraftAsync(
            ownerId.Value,
            id,
            request.EditedDraft ?? string.Empty,
            cancellationToken);

        if (updated is null)
        {
            // The service returns null when the job does not exist, is
            // not owned by this Admin, or has not completed successfully.
            // The first two are 404; the third is 409. The service does
            // not distinguish them, so the controller re-reads the job
            // to tell the two apart — and it re-reads it with the same
            // owner-scoped predicate, so a job belonging to another Admin
            // is still reported as 404.
            var existing = await _jobService.GetJobAsync(ownerId.Value, id, cancellationToken);

            if (existing is null)
            {
                return NotFound(new { message = $"AI generation job with ID '{id}' not found." });
            }

            return Conflict(new
            {
                message = $"AI generation job with ID '{id}' is not eligible for draft editing because it is {existing.Status}.",
            });
        }

        return Ok(ToResponse(updated));
    }

    // ---------------------------------------------------------------------
    // DELETE — permanently discard the persisted draft
    // ---------------------------------------------------------------------

    /// <summary>
    /// Permanently discard the persisted draft of a job.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>What it does.</b> It clears the job's generated result and its
    /// Admin-edited draft, so the translation is gone from the server and
    /// does not come back when the page is refreshed or reopened.
    /// </para>
    /// <para>
    /// <b>What it does not do.</b> It never deletes the job, never
    /// changes its status and never touches its timestamps, its owner or
    /// its <c>ReplacementJobId</c> link. The historical job record stays
    /// readable and stays linked to its successor. Only the <i>content</i>
    /// is discarded.
    /// </para>
    /// <para>
    /// <b>Its responses.</b> <c>200 OK</c> with the job's updated shape
    /// on success; <c>404 Not Found</c> when the job does not exist or
    /// does not belong to this Admin — the two are deliberately
    /// indistinguishable, so a 404 never confirms the job's existence to
    /// a non-owner; and <c>409 Conflict</c> when the job exists but is
    /// not eligible for a draft discard.
    /// </para>
    /// <para>
    /// <b>Its idempotency.</b> Discarding an already-discarded job
    /// succeeds and changes nothing.
    /// </para>
    /// </remarks>
    [HttpDelete("{id:guid}/draft")]
    [ProducesResponseType(typeof(AiGenerationJobResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DiscardDraft(
        [FromRoute] Guid id,
        CancellationToken cancellationToken = default)
    {
        var ownerId = ResolveOwnerId();
        if (ownerId is null)
        {
            return Unauthorized(new { message = "Unable to identify admin user." });
        }

        var updated = await _jobService.DiscardDraftAsync(
            ownerId.Value,
            id,
            cancellationToken);

        if (updated is null)
        {
            // The service returns null when the job does not exist, is
            // not owned by this Admin, or is not eligible for a draft
            // discard. The first two are 404; the third is 409. The
            // service does not distinguish them, so the controller
            // re-reads the job to tell the two apart — and it re-reads it
            // with the same owner-scoped predicate, so a job belonging to
            // another Admin is still reported as 404.
            var existing = await _jobService.GetJobAsync(ownerId.Value, id, cancellationToken);

            if (existing is null)
            {
                return NotFound(new { message = $"AI generation job with ID '{id}' not found." });
            }

            return Conflict(new
            {
                message = $"AI generation job with ID '{id}' is not eligible for draft discard because it is {existing.Status}.",
            });
        }

        return Ok(ToResponse(updated));
    }

    // ---------------------------------------------------------------------
    // POST — request cancellation
    // ---------------------------------------------------------------------

    /// <summary>
    /// Request the cancellation of a job.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The two outcomes are genuinely different and are reported
    /// differently:
    /// </para>
    /// <list type="bullet">
    ///   <item><description>
    ///   A <b>queued</b> job — including one waiting for a retry — never
    ///   occupied the worker slot, so it is cancelled immediately and is
    ///   terminal on return. The response is <c>200 OK</c>.
    ///   </description></item>
    ///   <item><description>
    ///   A <b>processing</b> job is only <i>cancel-requested</i>: the
    ///   upstream request is not aborted and the worker still holds the
    ///   global slot until the outstanding upstream call has genuinely
    ///   returned. The response is <c>202 Accepted</c>.
    ///   </description></item>
    /// </list>
    /// <para>
    /// A job that is already terminal in a state that cannot be cancelled
    /// is refused with <c>409 Conflict</c>.
    /// </para>
    /// </remarks>
    [HttpPost("{id:guid}/cancel")]
    [ProducesResponseType(typeof(AdminAiCancelGenerationJobResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(AdminAiCancelGenerationJobResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CancelJob(
        [FromRoute] Guid id,
        CancellationToken cancellationToken = default)
    {
        var ownerId = ResolveOwnerId();
        if (ownerId is null)
        {
            return Unauthorized(new { message = "Unable to identify admin user." });
        }

        var retention = RetentionWindow();

        var (job, alreadyCancelled) = await _jobService.RequestCancellationAsync(
            ownerId.Value,
            id,
            retention,
            cancellationToken);

        var response = new AdminAiCancelGenerationJobResponse
        {
            Id = job.Id,
            Status = job.Status,
            CancelRequested = job.CancelRequested,
            AlreadyCancelled = alreadyCancelled,
        };

        // A queued job is terminal on return: 200. A processing job is
        // only cancel-requested: 202.
        return alreadyCancelled
            ? Ok(response)
            : Accepted(response);
    }

    // ---------------------------------------------------------------------
    // POST — manual retry
    // ---------------------------------------------------------------------

    /// <summary>
    /// Create a new job from an eligible terminal job.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A manual retry creates a <b>new</b> job. It never resets, revives
    /// or reactivates the old row: a terminal job must never return to an
    /// active state, and its history must stay readable for the retention
    /// period. The new row carries a fresh id and points back at the job
    /// it replaces.
    /// </para>
    /// <para>
    /// The body may carry the Steam identity the replacement job is
    /// generated for. It is <b>optional</b>: a request with no body at all
    /// is the legacy behaviour and preserves the replaced job's own
    /// identity. A body that carries only one half of the identity is
    /// rejected with HTTP 400 rather than being completed from the
    /// replaced job.
    /// </para>
    /// <para>
    /// The response is <c>503 Service Unavailable</c> when the effective
    /// job switch is off, because a retry creates a job.
    /// </para>
    /// <para>
    /// The response is <c>409 Conflict</c> when the job being retried is
    /// not terminal, and when the Admin already has an active job — the
    /// one-active-job rule.
    /// </para>
    /// </remarks>
    [HttpPost("{id:guid}/retry")]
    [ProducesResponseType(typeof(AiGenerationJobResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> RetryJob(
        [FromRoute] Guid id,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)]
        AdminAiRetryGenerationJobRequest? request = null,
        CancellationToken cancellationToken = default)
    {
        // A retry creates a job, so it is gated by the same effective
        // switch as the create endpoint.
        if (!_jobOptions.EffectiveJobEnabled)
        {
            _logger.LogInformation(
                "[AdminAiJobs.RetryJob] Skipped: job processing is disabled.");
            return StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                new { message = AiErrorMessages.FeatureDisabled });
        }

        var ownerId = ResolveOwnerId();
        if (ownerId is null)
        {
            return Unauthorized(new { message = "Unable to identify admin user." });
        }

        var job = await _jobService.RetryJobAsync(ownerId.Value, id, request, cancellationToken);

        _logger.LogInformation(
            "[AdminAiJobs.RetryJob] Created replacement. JobId={JobId} ReplacesJobId={ReplacesJobId}",
            job.Id, job.ReplacementJobId);

        return CreatedAtAction(
            nameof(GetJob),
            new { id = job.Id },
            ToResponse(job));
    }

    // ---------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------

    /// <summary>
    /// Resolves the owner id from the authenticated principal.
    /// </summary>
    /// <returns>The owner's id, or <c>null</c> when it cannot be resolved.</returns>
    /// <remarks>
    /// The id comes from <see cref="ICurrentUserService.UserId"/>, which
    /// resolves <see cref="System.Security.Claims.ClaimTypes.NameIdentifier"/>
    /// with the project's established fallbacks. It is never taken from the
    /// request body, the route, or a query string.
    /// </remarks>
    private Guid? ResolveOwnerId() => _currentUserService.UserId;

    /// <summary>
    /// The retention window applied to a job this request moves to a
    /// terminal state.
    /// </summary>
    private TimeSpan RetentionWindow() =>
        TimeSpan.FromHours(_jobOptions.EffectiveRetentionHours);

    /// <summary>
    /// Projects a job row onto its Admin-facing response shape.
    /// </summary>
    /// <param name="job">The job row.</param>
    /// <returns>The response.</returns>
    /// <remarks>
    /// The persisted <c>jsonb</c> result is deserialised here rather than
    /// exposed as a raw string, so a client never has to parse JSON
    /// itself. A payload that cannot be deserialised yields a null
    /// translation rather than an error: the job itself is still readable.
    /// </remarks>
    private static AiGenerationJobResponse ToResponse(Repos.Models.AiGenerationJobs job)
    {
        return new AiGenerationJobResponse
        {
            Id = job.Id,
            OperationType = job.OperationType,
            SteamAppId = job.SteamAppId,
            ProductId = job.ProductId,
            ProductName = job.ProductName,
            Status = job.Status,
            Stage = job.Stage,
            ProgressMessage = job.ProgressMessage,
            AttemptCount = job.AttemptCount,
            CancelRequested = job.CancelRequested,
            CreatedAt = job.CreatedAt,
            StartedAt = job.StartedAt,
            UpdatedAt = job.UpdatedAt,
            CompletedAt = job.CompletedAt,
            NextAttemptAt = job.NextAttemptAt,
            ExpiresAt = job.ExpiresAt,
            ErrorCode = job.ErrorCode,
            ErrorMessage = job.ErrorMessage,
            EditedDraft = job.EditedDraft,
            Translation = DeserializeTranslation(job.Result),
            ReplacementJobId = job.ReplacementJobId,
        };
    }

    /// <summary>
    /// Deserialises the persisted <c>jsonb</c> result into the translation
    /// response.
    /// </summary>
    /// <param name="result">The persisted payload, or <c>null</c>.</param>
    /// <returns>The translation, or <c>null</c>.</returns>
    private static AiDescriptionTranslationResponse? DeserializeTranslation(string? result)
    {
        if (string.IsNullOrWhiteSpace(result))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<AiDescriptionTranslationResponse>(
                result, ResultJsonOptions);
        }
        catch (JsonException)
        {
            // A payload the current contract cannot read must not make the
            // whole job unreadable. The job's state, error and draft are
            // still returned.
            return null;
        }
    }
}
