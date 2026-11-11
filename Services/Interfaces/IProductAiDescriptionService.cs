using Services.DTOs;

namespace Services.Interfaces;

/// <summary>
/// Service contract for translating an English Steam description into
/// Vietnamese via the HotWaterGas_AI Python FastAPI service, translation
/// endpoint (<c>POST /internal/descriptions/generate</c>).
/// </summary>
/// <remarks>
/// <para>
/// This is the single AI description generation contract. The earlier
/// v1 and v2 contracts were retired: their Python endpoints are gone,
/// and the surviving contract is the translation contract implemented
/// against the canonical Python route.
/// </para>
/// <para>
/// Implementations MUST:
/// </para>
/// <list type="bullet">
///   <item>Throw <see cref="Services.Implementations.ApiException"/> for
///     every documented failure mode, with a sanitised canned message
///     (never raw SDK / HTTP / Python exception details).</item>
///   <item>Refuse to call the upstream service when the feature is
///     disabled or when required configuration is missing.</item>
///   <item>Never forward the caller's <c>Authorization</c> header or any
///     admin JWT to the Python service. Only <c>X-Internal-Token</c> is
///     sent upstream.</item>
///   <item>Never write to the database. The translation is for human
///     review; an administrator decides what, if anything, to apply.</item>
///   <item>Never log the internal token, the request body, the response
///     body, the translated text, or any evidence excerpt.</item>
///   <item>Never retry or auto-regenerate.</item>
///   <item>Never accept a caller-supplied downstream URL. The upstream
///     route is fixed, so the service can never be turned into a
///     general-purpose fetcher.</item>
/// </list>
/// </remarks>
public interface IProductAiDescriptionService
{
    /// <summary>
    /// Translate the English Steam description for the asserted App ID
    /// into Vietnamese.
    /// </summary>
    /// <param name="request">
    /// The admin-supplied product name and the Steam App ID to
    /// translate. The App ID is asserted by the caller; it is never
    /// inferred from the name.
    /// </param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <exception cref="Services.Implementations.ApiException">
    /// Thrown with a sanitised message and a stable HTTP status code for
    /// every documented failure mode.
    /// </exception>
    Task<AiDescriptionTranslationResponse> GenerateDescriptionAsync(
        AdminAiGenerateDescriptionRequest request,
        CancellationToken cancellationToken = default);
}
