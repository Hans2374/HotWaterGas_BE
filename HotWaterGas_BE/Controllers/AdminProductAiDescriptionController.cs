using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Services.DTOs;
using Services.Implementations;
using Services.Interfaces;

namespace HotWaterGas_BE.Controllers;

/// <summary>
/// Admin-only endpoint for translating an English Steam store
/// description into Vietnamese via the HotWaterGas_AI Python service,
/// translation endpoint (<c>POST /internal/descriptions/generate</c>).
/// </summary>
/// <remarks>
/// <para>
/// <b>One AI implementation.</b> This is the only AI description
/// generation controller. It depends on the single
/// <see cref="IProductAiDescriptionService"/> contract, which is bound
/// to the canonical <c>Ai:Service</c> configuration section, so the
/// endpoint can be activated — and can reach its own feature-disabled
/// handling — without any legacy configuration being present.
/// </para>
/// <para>
/// <b>The canonical and the compatibility route.</b> The canonical public
/// route is <c>POST /api/admin/products/generate-description</c>. The
/// version-suffixed route <c>generate-description-v3</c> is retained as
/// a <b>temporary compatibility alias</b>: it is the same handler, so
/// the request contract, the response contract and the status codes are
/// identical. It exists only so that a frontend that has not yet been
/// updated keeps working unchanged. The alias is deliberately excluded
/// from the OpenAPI document, so the published contract advertises only
/// the canonical route.
/// </para>
/// <para>
/// <b>The Python endpoint is never exposed to the browser.</b> The
/// browser talks to this controller over the authenticated admin API;
/// this controller talks to the Python service with the internal
/// service-to-service token. The Python route is not reachable from the
/// frontend, and the internal token is never sent to it.
/// </para>
/// <para>
/// <b>The controller does NOT touch the database.</b> The translation is
/// returned to the caller for human review; the admin saves it (or not)
/// through the existing Create / Update endpoints. The Steam App ID is
/// transient: it is never persisted.
/// </para>
/// </remarks>
[ApiController]
[Route("api/admin/products")]
[Authorize(Roles = "Admin")]
public class AdminProductAiDescriptionController : ControllerBase
{
    /// <summary>
    /// The canonical public route for the AI description translation.
    /// </summary>
    public const string CanonicalRoute = "generate-description";

    /// <summary>
    /// The temporary compatibility alias for the same handler. It is the
    /// route the endpoint was published under before the rename.
    /// </summary>
    public const string LegacyRoute = "generate-description-v3";

    private readonly IProductAiDescriptionService _aiService;
    private readonly ProductAiDescriptionOptions _aiOptions;
    private readonly ILogger<AdminProductAiDescriptionController> _logger;

    public AdminProductAiDescriptionController(
        IProductAiDescriptionService aiService,
        IOptions<ProductAiDescriptionOptions> aiOptions,
        ILogger<AdminProductAiDescriptionController> logger)
    {
        _aiService = aiService;
        _aiOptions = aiOptions?.Value ?? new ProductAiDescriptionOptions();
        _logger = logger;
    }

    /// <summary>
    /// Translate the English Steam description for an asserted App ID
    /// into Vietnamese.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The response carries three things that matter to a caller:
    /// </para>
    /// <list type="bullet">
    ///   <item>It is a <b>translation</b> of an existing store
    ///     description, not a draft composed from scattered facts. The
    ///     model only translates; it never invents.</item>
    ///   <item>It carries a <b>warning collection</b> with stable codes
    ///     and severities, so a consumer can tell a truncated translation
    ///     from a short one without parsing prose.</item>
    ///   <item>It carries <b>description-source metadata</b>: which Steam
    ///     fields were translated, whether the source was truncated, and
    ///     whether the source carried enough material for the target
    ///     length.</item>
    /// </list>
    /// <para>
    /// The Steam App ID is asserted by the caller and validated against
    /// the retrieved title upstream. It is never inferred from the
    /// product name, and an App ID that identifies a different game
    /// fails the call with HTTP 409 rather than attaching the wrong
    /// description to the wrong product.
    /// </para>
    /// <para>
    /// Nothing here is persisted. The translation is returned for human
    /// review; an administrator decides what, if anything, to apply, and
    /// saving goes through the existing Create / Update endpoints.
    /// </para>
    /// </remarks>
    [HttpPost(CanonicalRoute)]
    [ProducesResponseType(typeof(AiDescriptionTranslationResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status413PayloadTooLarge)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    [ProducesResponseType(StatusCodes.Status504GatewayTimeout)]
    public async Task<IActionResult> GenerateDescription(
        [FromBody] AdminAiGenerateDescriptionRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            return BadRequest(new { message = "Request body is required." });
        }

        // The feature flag is checked here as well as in the service, so
        // that a disabled feature returns a controlled response without
        // any work — no upstream call.
        if (!_aiOptions.Enabled)
        {
            _logger.LogInformation(
                "[AdminProductAi.GenerateDescription] Skipped: feature disabled.");
            return StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                new { message = AiErrorMessages.FeatureDisabled });
        }

        if (string.IsNullOrWhiteSpace(request.ProductName))
        {
            return BadRequest(new { message = "Product name is required." });
        }

        // The Steam App ID is **required** for this path: the English
        // source is the Steam store description, so without an App ID
        // there is nothing to translate. It is asserted by the caller and
        // never inferred from the product name — an inferred App ID would
        // silently attach another game's description to this product.
        if (!request.SteamAppId.HasValue)
        {
            return BadRequest(new { message = "A Steam App ID is required." });
        }

        if (request.SteamAppId is int appId
            && (appId < AiLimits.MinSteamAppId || appId > AiLimits.MaxSteamAppId))
        {
            return BadRequest(new { message = AiErrorMessages.InvalidRequest });
        }

        // The service throws ApiException on every failure mode; the
        // existing global middleware converts that to a JSON response
        // with the status the service chose (404, 409, 413, 502, 503,
        // 504, ...).
        var response = await _aiService.GenerateDescriptionAsync(
            new AdminAiGenerateDescriptionRequest
            {
                ProductName = request.ProductName.Trim(),
                SteamAppId = request.SteamAppId,
            },
            cancellationToken);

        // Log only non-sensitive metadata. Never the translated text, the
        // evidence excerpts, or the request body.
        _logger.LogInformation(
            "[AdminProductAi.GenerateDescription] Translated. "
            + "ProductNameLength={ProductNameLength} ModelId={ModelId} "
            + "WordCount={WordCount} WithinTargetRange={WithinTargetRange} "
            + "WarningCount={WarningCount} SourceTruncated={SourceTruncated}",
            request.ProductName.Trim().Length,
            response.Model?.ModelId,
            response.Description?.WordCount,
            response.Description?.WithinTargetRange,
            response.Warnings?.Count ?? 0,
            response.DescriptionSource?.Truncated);

        return Ok(response);
    }

    /// <summary>
    /// The temporary compatibility alias for
    /// <see cref="GenerateDescription"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the route the endpoint was published under before the
    /// rename. It is a thin delegation: the same handler serves both
    /// routes, so the request schema, the response schema and the status
    /// codes are identical.
    /// </para>
    /// <para>
    /// It exists only so that a frontend that has not yet been updated
    /// keeps working unchanged. It is deliberately excluded from the
    /// OpenAPI document, so the published contract advertises only the
    /// canonical route.
    /// </para>
    /// <para>
    /// <b>This alias is transitional.</b> It must not become a permanent
    /// reason to keep a version-suffixed public route. The target state
    /// is one neutral public route and one AI implementation.
    /// </para>
    /// </remarks>
    [HttpPost(LegacyRoute)]
    [ApiExplorerSettings(IgnoreApi = true)]
    [ProducesResponseType(typeof(AiDescriptionTranslationResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status413PayloadTooLarge)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    [ProducesResponseType(StatusCodes.Status504GatewayTimeout)]
    public Task<IActionResult> GenerateDescriptionLegacy(
        [FromBody] AdminAiGenerateDescriptionRequest request,
        CancellationToken cancellationToken = default)
        => GenerateDescription(request, cancellationToken);
}
