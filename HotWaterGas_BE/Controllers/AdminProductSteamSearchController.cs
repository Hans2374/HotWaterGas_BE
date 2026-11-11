using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Services.DTOs;
using Services.Implementations;
using Services.Interfaces;

namespace HotWaterGas_BE.Controllers;

/// <summary>
/// Admin-only endpoint for searching the Steam Store for candidate
/// games, via the HotWaterGas_AI Python service
/// (<c>POST /internal/steam/search</c>).
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this controller is separate from
/// <see cref="AdminProductAiDescriptionController"/>.</b> The two
/// integrations are independent: they have independent service
/// contracts, independent
/// DTOs, independent enable switches and independent upstream routes.
/// Keeping the search action on its own controller means the search
/// integration can be activated — and can reach its own feature-disabled
/// handling — without any AI description configuration being present,
/// and without the generation controller being touched.
/// </para>
/// <para>
/// <b>What the endpoint does not do.</b> A Steam search result is a
/// <b>candidate</b> — a pointer to a store app that might be the
/// product the admin is looking for. It is not a verified product fact.
/// Accordingly this controller:
/// </para>
/// <list type="bullet">
///   <item>never writes to the product database,</item>
///   <item>never invokes a product Create or Update service,</item>
///   <item>never creates or modifies evidence,</item>
///   <item>never accepts a caller-supplied Python URL, and</item>
///   <item>never forwards the administrator's JWT to the Python service.</item>
/// </list>
/// <para>
/// It also does not filter by product type. Steam reports
/// <c>type="app"</c> for a full game, a demo and a soundtrack alike, so
/// deciding what a candidate really is belongs to the later
/// <c>appdetails</c> stage.
/// </para>
/// <para>
/// The Steam feature switch lives in the Python service. This controller
/// does not override it and cannot bypass it: the upstream answers
/// HTTP 503 when the feature is off, and that answer is surfaced to the
/// admin as-is.
/// </para>
/// </remarks>
[ApiController]
[Route("api/admin/products")]
[Authorize(Roles = "Admin")]
public class AdminProductSteamSearchController : ControllerBase
{
    private readonly IProductSteamSearchService _steamSearchService;
    private readonly ProductSteamSearchOptions _searchOptions;
    private readonly ILogger<AdminProductSteamSearchController> _logger;

    public AdminProductSteamSearchController(
        IProductSteamSearchService steamSearchService,
        Microsoft.Extensions.Options.IOptions<ProductSteamSearchOptions> searchOptions,
        ILogger<AdminProductSteamSearchController> logger)
    {
        _steamSearchService = steamSearchService;
        _searchOptions = searchOptions?.Value ?? new ProductSteamSearchOptions();
        _logger = logger;
    }

    /// <summary>
    /// Search the Steam Store for candidate games matching the supplied
    /// query.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The response carries the candidates in Steam's relevance order
    /// plus the counters needed to interpret them. An empty candidate
    /// list is a <b>successful</b> result: it means Steam reported no
    /// usable match, which is not an error.
    /// </para>
    /// <para>
    /// Nothing is persisted. The candidates are returned for the admin to
    /// review; choosing one, and saving it, goes through the existing
    /// Create / Update endpoints.
    /// </para>
    /// </remarks>
    [HttpPost("search-steam-games")]
    [ProducesResponseType(typeof(SteamSearchResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    [ProducesResponseType(StatusCodes.Status504GatewayTimeout)]
    public async Task<IActionResult> SearchSteamGames(
        [FromBody] AdminSteamSearchRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            return BadRequest(new { message = "Request body is required." });
        }

        // The feature flag is checked here as well as in the service, so
        // that a disabled feature returns a controlled response without
        // any work — no upstream call at all.
        if (!_searchOptions.Enabled)
        {
            _logger.LogInformation(
                "[AdminProductSteamSearch.SearchSteamGames] Skipped: feature disabled.");
            return StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                new { message = SteamSearchErrorMessages.FeatureDisabled });
        }

        if (string.IsNullOrWhiteSpace(request.Query))
        {
            return BadRequest(new { message = "Search query is required." });
        }

        // The service throws ApiException on every failure mode; the
        // existing global middleware converts that to a JSON response
        // with the status the service chose (400, 429, 502, 503, 504).
        var response = await _steamSearchService.SearchSteamGamesAsync(
            request, cancellationToken);

        // Log only non-sensitive metadata. Never the query text, the
        // internal token, the upstream body, or the candidate data.
        _logger.LogInformation(
            "[AdminProductSteamSearch.SearchSteamGames] Completed. "
            + "CandidateCount={CandidateCount} Total={Total} InvalidCount={InvalidCount} "
            + "TruncatedCount={TruncatedCount}",
            response.CandidateCount,
            response.Total,
            response.InvalidCount,
            response.TruncatedCount);

        return Ok(response);
    }
}
