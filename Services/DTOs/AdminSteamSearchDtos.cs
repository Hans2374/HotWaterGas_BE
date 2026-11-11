using System.ComponentModel.DataAnnotations;

namespace Services.DTOs;

// ─────────────────────────────────────────────────────────────────────────────
// .NET-side request/response DTOs for the admin Steam Store Search route.
//
// These mirror the Python FastAPI search contract in HotWaterGas_AI
// (app/schemas/steam_search.py). They are deliberately separate from
// AdminAiDescriptionDtos.cs: the search contract is a
// candidate lookup, not a description draft, and it has no evidence,
// no verification state and no model metadata.
//
// Nothing in this file is persisted. A search result is a CANDIDATE —
// a pointer to a Steam app that might be the product the admin is
// looking for. It is not a verified product fact, and the price,
// metascore and platform fields the upstream also knows are
// deliberately NOT exposed: the admin needs enough to choose a
// candidate, and nothing more.
//
// JSON NAMING: two conventions are in play, exactly as in the AI
// description path.
//
//   * Toward Python: the Python service speaks snake_case. The
//     Python-facing DTOs below are serialized and deserialized with
//     JsonNamingPolicy.SnakeCaseLower by the service that owns the
//     HttpClient.
//   * Toward the browser: the public admin API speaks camelCase, which
//     is ASP.NET Core's default and the convention the existing admin
//     endpoints and the React frontend already use.
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>
/// The public HTTP request accepted by the admin Steam search endpoint.
/// </summary>
/// <remarks>
/// <para>
/// The request carries <b>only</b> the query. There is deliberately no
/// URL, host, endpoint, App ID, page size or pagination parameter: the
/// upstream route is fixed, and the candidate count is capped
/// server-side, so a caller cannot widen the upstream request or point
/// the backend at an arbitrary address.
/// </para>
/// </remarks>
public class AdminSteamSearchRequest
{
    /// <summary>
    /// The game title to search for. Required.
    /// </summary>
    /// <remarks>
    /// The upstream rejects a blank query and a query longer than 200
    /// characters with HTTP 422. The length is capped here as well so an
    /// oversized value fails fast with an actionable 400 instead of
    /// spending an upstream round-trip on a request that is certain to
    /// fail.
    /// </remarks>
    [Required(AllowEmptyStrings = false)]
    [StringLength(SteamSearchLimits.MaxQueryLength, MinimumLength = 1)]
    public string Query { get; set; } = string.Empty;
}

/// <summary>
/// The Python-facing request body (<c>{"query": "..."}</c>).
/// </summary>
/// <remarks>
/// This type exists so the Python contract is expressed once, in one
/// place, instead of being hand-written as a JSON string. It is
/// serialized in snake_case by the service that owns the
/// <see cref="HttpClient"/>.
/// </remarks>
public class SteamSearchUpstreamRequest
{
    /// <summary>
    /// The game title to search for. Required. Mirrors the upstream
    /// contract's <c>query</c> field exactly.
    /// </summary>
    [Required(AllowEmptyStrings = false)]
    public string Query { get; set; } = string.Empty;
}

/// <summary>
/// The literal limits enforced by the Python search contract.
/// </summary>
/// <remarks>
/// These mirror <c>DEFAULT_MAX_QUERY_LENGTH</c> in
/// <c>HotWaterGas_AI/app/retrieval/steam_search.py</c>. They are
/// duplicated here so the .NET layer can reject an oversized query with
/// an actionable HTTP 400 before spending an upstream round-trip on a
/// request that is certain to fail.
/// </remarks>
public static class SteamSearchLimits
{
    /// <summary>Maximum length of the search query, in characters.</summary>
    public const int MaxQueryLength = 200;
}

/// <summary>
/// The candidate list returned by the Python search service.
/// </summary>
/// <remarks>
/// The properties are declared in snake_case because this type is
/// deserialized with <c>JsonNamingPolicy.SnakeCaseLower</c>, which
/// matches the Python contract's own field names exactly. It is a
/// wire-only type: it never reaches the browser.
/// </remarks>
public class SteamSearchUpstreamResponse
{
    /// <summary>The number of results Steam reports for the query.</summary>
    public int? Total { get; set; }

    /// <summary>The number of candidates returned in this response.</summary>
    public int CandidateCount { get; set; }

    /// <summary>The number of returned items discarded as unusable.</summary>
    public int? InvalidCount { get; set; }

    /// <summary>The number of valid candidates dropped by the cap.</summary>
    public int? TruncatedCount { get; set; }

    /// <summary>
    /// The candidates, in Steam's relevance order.
    /// </summary>
    /// <remarks>
    /// Deliberately nullable with no initializer, so that a response which
    /// omits the key entirely deserializes to <see langword="null"/> and
    /// can be told apart from a response that carries an explicit empty
    /// list. The upstream contract always emits the key, so a missing one
    /// means the body is not the contract we expect. An explicit empty
    /// list is legitimate — it means Steam reported no usable match.
    /// </remarks>
    public List<SteamSearchUpstreamCandidate>? Candidates { get; set; }
}

/// <summary>
/// One candidate as the Python service reports it.
/// </summary>
/// <remarks>
/// Wire-only type. The public candidate DTO is a separate, narrower
/// type, so that the raw Steam fields the upstream also knows about
/// cannot leak into the browser response by accident.
/// </remarks>
public class SteamSearchUpstreamCandidate
{
    /// <summary>The Steam App ID of the candidate.</summary>
    public int AppId { get; set; }

    /// <summary>The candidate's title.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Steam's raw type string. Informational only.</summary>
    public string? Type { get; set; }

    /// <summary>URL of the candidate's capsule image.</summary>
    public string? TinyImage { get; set; }
}

/// <summary>
/// The public response returned to the admin browser.
/// </summary>
/// <remarks>
/// <para>
/// This is the narrow, public projection of the upstream response. It
/// carries exactly the counters and the candidate fields the admin needs
/// to choose a candidate — and nothing else. In particular it carries
/// no price, no metascore, no platform flags and no evidence, because a
/// search result is a candidate rather than a verified product fact.
/// </para>
/// <para>
/// The properties are PascalCase and are serialized to the browser in
/// camelCase by ASP.NET Core's default web policy, which is the
/// convention every other admin endpoint uses.
/// </para>
/// </remarks>
public class SteamSearchResponseDto
{
    /// <summary>
    /// The number of results Steam reports for the query, when available.
    /// It counts Steam's own matches, which may exceed the number of
    /// returned candidates.
    /// </summary>
    public int? Total { get; set; }

    /// <summary>The number of candidates returned in this response.</summary>
    public int CandidateCount { get; set; }

    /// <summary>
    /// The number of returned items that were discarded because they
    /// carried no usable App ID or title, when available.
    /// </summary>
    public int? InvalidCount { get; set; }

    /// <summary>
    /// The number of valid candidates dropped because the candidate cap
    /// had already been reached, when available.
    /// </summary>
    public int? TruncatedCount { get; set; }

    /// <summary>The candidates, in Steam's relevance order.</summary>
    public List<SteamSearchCandidateDto> Candidates { get; set; } = new();
}

/// <summary>
/// One candidate in the public response.
/// </summary>
public class SteamSearchCandidateDto
{
    /// <summary>The Steam App ID of the candidate.</summary>
    public int AppId { get; set; }

    /// <summary>The candidate's title as Steam reports it.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Steam's raw type string (observed: <c>"app"</c>). Informational
    /// only — it does not distinguish a full game from a demo or a
    /// soundtrack, so the admin must not treat it as a product type.
    /// </summary>
    public string? Type { get; set; }

    /// <summary>URL of the candidate's capsule image, when Steam reports one.</summary>
    public string? TinyImage { get; set; }
}

/// <summary>
/// The canonical error envelope returned by the Python service on any
/// non-2xx status.
/// </summary>
/// <remarks>
/// Documented as <c>{"code": "...", "message": "..."}</c>. The
/// <see cref="Code"/> is read for classification and logging only; the
/// upstream message is never echoed back to the browser.
/// </remarks>
public class SteamSearchUpstreamErrorEnvelope
{
    /// <summary>The machine-readable error code, for example <c>steam_search_cooldown</c>.</summary>
    public string? Code { get; set; }

    /// <summary>
    /// The public message. Read for classification and logging only —
    /// it is never echoed back to the admin.
    /// </summary>
    public string? Message { get; set; }
}

/// <summary>
/// The literal error codes the Python search contract uses.
/// </summary>
/// <remarks>
/// These are plain strings rather than C# enums on purpose: the Python
/// contract defines a closed set, but a consumer that binds an unknown
/// value to an enum either throws or silently maps to a default, and
/// both would turn a forward-compatible upstream extension into a
/// data-loss bug. A string round-trips any future value intact.
/// </remarks>
public static class SteamSearchErrorCodes
{
    /// <summary>The internal token was missing or wrong.</summary>
    public const string Unauthorized = "unauthorized";

    /// <summary>The Python service has no internal token configured.</summary>
    public const string InternalTokenNotConfigured = "internal_token_not_configured";

    /// <summary>The request payload failed validation.</summary>
    public const string InvalidRequest = "invalid_request";

    /// <summary>The search query was empty or too long.</summary>
    public const string InvalidQuery = "invalid_steam_search_query";

    /// <summary>The same query was searched too recently.</summary>
    public const string SearchCooldown = "steam_search_cooldown";

    /// <summary>Steam itself is rate-limiting the search endpoint.</summary>
    public const string UpstreamRateLimited = "steam_rate_limited";

    /// <summary>The Steam feature is switched off in the Python service.</summary>
    public const string FeatureDisabled = "steam_search_disabled";

    /// <summary>The Python service could not complete the search.</summary>
    public const string UpstreamUnavailable = "steam_search_unavailable";
}

/// <summary>
/// The canned, sanitised messages used by the Steam search integration.
/// </summary>
/// <remarks>
/// <para>
/// These strings are the <b>only</b> text this path ever returns to a
/// client on a failure. They deliberately carry no upstream detail, no
/// host, no port, no token, and no exception text.
/// </para>
/// </remarks>
public static class SteamSearchErrorMessages
{
    /// <summary>The .NET-side Steam search feature is switched off.</summary>
    public const string FeatureDisabled =
        "Steam game search is currently disabled.";

    /// <summary>The upstream is not configured correctly.</summary>
    public const string NotConfigured =
        "Steam game search is not configured.";

    /// <summary>The admin-supplied query failed validation.</summary>
    public const string InvalidRequest =
        "The Steam search request is invalid.";

    /// <summary>The Python service could not be reached.</summary>
    public const string UpstreamUnreachable =
        "Steam game search is currently unreachable. Please try again later.";

    /// <summary>The Python service did not answer in time.</summary>
    public const string UpstreamTimeout =
        "Steam game search timed out. Please try again later.";

    /// <summary>
    /// The Python service refused the request because the same query was
    /// searched too recently. The admin should wait a moment.
    /// </summary>
    public const string Cooldown =
        "This search was performed too recently. Please wait a moment and try again.";

    /// <summary>The Python service or Steam is rate-limiting requests.</summary>
    public const string UpstreamRateLimited =
        "Steam game search is currently busy. Please try again later.";

    /// <summary>The Steam feature is switched off in the Python service.</summary>
    public const string UpstreamFeatureDisabled =
        "Steam game search is currently disabled on the AI service.";

    /// <summary>The Python service returned something unusable.</summary>
    public const string UpstreamInvalid =
        "Steam game search returned an invalid response.";
}
