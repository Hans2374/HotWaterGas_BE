using Services.DTOs;

namespace Services.Interfaces;

/// <summary>
/// Service contract for searching the Steam Store through the
/// HotWaterGas_AI Python FastAPI service
/// (<c>POST /internal/steam/search</c>).
/// </summary>
/// <remarks>
/// <para>
/// This is a sibling of <see cref="IProductAiDescriptionGenerator"/>, not
/// a replacement and not an extension of it. It has its own interface,
/// its own implementation, its own DTOs and its own upstream route. The
/// generation service and its contract are unchanged.
/// </para>
/// <para>
/// Implementations MUST:
/// </para>
/// <list type="bullet">
///   <item>Throw <see cref="Services.Implementations.ApiException"/> for
///     every documented failure mode, with a sanitised canned message
///     (never raw HTTP / Python exception details).</item>
///   <item>Refuse to call the upstream service when the feature is
///     disabled or when required configuration is missing.</item>
///   <item>Never forward the caller's <c>Authorization</c> header or any
///     admin JWT to the Python service. Only <c>X-Internal-Token</c> is
///     sent upstream.</item>
///   <item>Never write to the database. A search result is a candidate
///     returned for review; the admin decides what, if anything, to do
///     with it.</item>
///   <item>Never create or modify evidence. A candidate is not a fact.</item>
///   <item>Never log the query text, the internal token, the raw
///     upstream body, or any candidate data.</item>
///   <item>Never retry. A rate-limited or failed search is reported, not
///     retried.</item>
/// </list>
/// </remarks>
public interface IProductSteamSearchService
{
    /// <summary>
    /// Search the Steam Store for candidates matching the supplied query.
    /// </summary>
    /// <param name="request">
    /// The admin-supplied query. The query text is the only input; there
    /// is no URL, host or App ID parameter.
    /// </param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <exception cref="Services.Implementations.ApiException">
    /// Thrown with a sanitised message and a stable HTTP status code for
    /// every documented failure mode.
    /// </exception>
    Task<SteamSearchResponseDto> SearchSteamGamesAsync(
        AdminSteamSearchRequest request,
        CancellationToken cancellationToken = default);
}
