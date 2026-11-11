using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Services.DTOs;
using Services.Interfaces;

namespace Services.Implementations;

/// <summary>
/// HTTP client wrapper for the HotWaterGas_AI Python service, Steam Store
/// Search endpoint (<c>POST /internal/steam/search</c>).
/// </summary>
/// <remarks>
/// <para>
/// <b>Relationship to the AI description service.</b> This type is a
/// sibling of <see cref="ProductAiDescriptionService"/>, not a
/// replacement. It has its own interface, its own DTOs, its own enable
/// switch and its own upstream route. The generation service is not
/// modified, and no search logic is merged into it.
/// </para>
/// <para>
/// <b>Shared credential, separate switch.</b> The upstream base URL and
/// the <c>X-Internal-Token</c> are read from
/// <see cref="ProductAiDescriptionOptions"/>, the neutral model bound to
/// the canonical <c>Ai:Service</c> section, because the Steam search and
/// the AI description generation talk to the same Python service and
/// therefore share one credential. This type's own
/// <see cref="ProductSteamSearchOptions.Enabled"/> switch is a
/// <b>separate</b> flag: turning it on does not enable the Steam feature
/// in the Python service, which remains the sole authority on that.
/// </para>
/// <para>
/// <b>Construction never throws.</b> The Steam search integration is
/// optional and disabled by default, and a backend that has never been
/// configured for it must still start and must still resolve the service
/// from the container. Every configuration problem is therefore reported
/// at <i>request</i> time as a controlled, sanitised
/// <see cref="ApiException"/>.
/// </para>
/// <para>
/// <b>Design notes</b>
/// </para>
/// <list type="bullet">
///   <item>The internal token is added to every request as the
///     <c>X-Internal-Token</c> header. It is read from
///     <see cref="ProductAiDescriptionOptions.InternalToken"/>; it is
///     never logged or returned in any error message.</item>
///   <item>Only <c>X-Internal-Token</c> is sent upstream. The caller's
///     <c>Authorization</c> header — the administrator's JWT — is never
///     forwarded to the Python service. Each request builds a fresh
///     <see cref="HttpRequestMessage"/> that starts with no headers, so
///     there is no ambient header to leak.</item>
///   <item>The upstream URL is fixed. There is no caller-supplied URL, so
///     the service can never be turned into a general-purpose fetcher.</item>
///   <item>The HTTP client's overall timeout is set from
///     <see cref="ProductSteamSearchOptions.EffectiveTimeoutSeconds"/>,
///     and an explicit deadline is enforced around the send so a
///     transport that ignores cancellation still yields a prompt 504.</item>
///   <item>The response body is read into memory and discarded after
///     parsing so it never lands in the logger.</item>
///   <item>Every error path raises <see cref="ApiException"/> with a
///     canned, sanitised message. No Python stack traces, no raw HTTP
///     response bodies, no token, no internal URL ever crosses this
///     boundary back to the .NET caller.</item>
///   <item>Nothing is written to the database, and no evidence is
///     created. A search result is a candidate, not a product fact.</item>
/// </list>
/// </remarks>
public class ProductSteamSearchService : IProductSteamSearchService
{
    /// <summary>
    /// Canned, sanitised messages for every public-facing error path.
    /// </summary>
    /// <remarks>
    /// The messages themselves live in <see cref="SteamSearchErrorMessages"/>
    /// so that the controller and this service can never drift apart. The
    /// aliases below keep the call sites short and readable.
    /// </remarks>
    private static class SanitisedMessages
    {
        public const string FeatureDisabled = SteamSearchErrorMessages.FeatureDisabled;
        public const string NotConfigured = SteamSearchErrorMessages.NotConfigured;
        public const string InvalidRequest = SteamSearchErrorMessages.InvalidRequest;
        public const string UpstreamUnreachable = SteamSearchErrorMessages.UpstreamUnreachable;
        public const string UpstreamTimeout = SteamSearchErrorMessages.UpstreamTimeout;
        public const string Cooldown = SteamSearchErrorMessages.Cooldown;
        public const string UpstreamRateLimited = SteamSearchErrorMessages.UpstreamRateLimited;
        public const string UpstreamFeatureDisabled = SteamSearchErrorMessages.UpstreamFeatureDisabled;
        public const string UpstreamInvalid = SteamSearchErrorMessages.UpstreamInvalid;
    }

    /// <summary>
    /// Stable HTTP status codes returned to the .NET caller for each
    /// documented failure mode.
    /// </summary>
    private static class PublicStatus
    {
        public const int ServiceUnavailable = 503;
        public const int BadGateway = 502;
        public const int GatewayTimeout = 504;
        public const int BadRequest = 400;
        public const int TooManyRequests = 429;
    }

    /// <summary>
    /// The Python Steam search route path, appended to the configured
    /// base URL. The path is fixed; no caller input reaches it.
    /// </summary>
    private const string SearchRoutePath = "/internal/steam/search";

    /// <summary>
    /// Python emits snake_case; the .NET DTOs use PascalCase. The default
    /// web policy already maps camelCase, but Python uses full snake_case
    /// ("app_id", "tiny_image"), so we need a snake_case naming policy for
    /// the outbound request and a matching one for the inbound response.
    /// </summary>
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        // Match the Python side's ``exclude_none=True`` so the measured
        // request size reflects the payload that actually carries
        // information.
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly HttpClient _httpClient;
    private readonly ProductSteamSearchOptions _options;
    private readonly ProductAiDescriptionOptions _upstreamOptions;
    private readonly ILogger<ProductSteamSearchService> _logger;

    /// <summary>
    /// Construct the Steam search service.
    /// </summary>
    /// <remarks>
    /// This constructor deliberately performs <b>no</b> configuration
    /// validation. The integration is optional and disabled by default;
    /// throwing here would prevent a backend with no Steam search
    /// configuration from starting, and would prevent the service from
    /// being resolved at all. Configuration problems surface as a
    /// controlled HTTP 503 when a request is actually made.
    /// </remarks>
    /// <param name="httpClient">The typed <see cref="HttpClient"/>.</param>
    /// <param name="options">
    /// The Steam-specific options: the .NET-side enable switch and the
    /// bounded timeout for a Steam lookup.
    /// </param>
    /// <param name="upstreamOptions">
    /// The shared AI service options, bound to the canonical
    /// <c>Ai:Service</c> section. They supply the upstream base URL and
    /// the internal token, which the Steam search shares with the AI
    /// description generation because both address the same Python
    /// service.
    /// </param>
    /// <param name="logger">The logger.</param>
    public ProductSteamSearchService(
        HttpClient httpClient,
        IOptions<ProductSteamSearchOptions> options,
        IOptions<ProductAiDescriptionOptions> upstreamOptions,
        ILogger<ProductSteamSearchService> logger)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _upstreamOptions = upstreamOptions?.Value
            ?? throw new ArgumentNullException(nameof(upstreamOptions));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public async Task<SteamSearchResponseDto> SearchSteamGamesAsync(
        AdminSteamSearchRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        // ── 1. Master switch ──────────────────────────────────────────
        // Fail closed before anything else. This check lives in the
        // service (not just the route) so that no upstream call can be
        // made while the feature is off, whatever the caller does.
        if (!_options.Enabled)
        {
            _logger.LogInformation(
                "[ProductSteamSearch.Search] Skipped: feature disabled.");
            throw new ApiException(PublicStatus.ServiceUnavailable, SanitisedMessages.FeatureDisabled);
        }

        // ── 2. Required configuration ──────────────────────────────────
        // The base URL and the shared internal token come from the
        // shared AI section. Validated here, at request time, so a
        // misconfigured deployment fails closed with a sanitised error
        // instead of throwing during construction or startup.
        string url;
        try
        {
            url = BuildRequestUrl(_upstreamOptions.BaseUrl);
        }
        catch (Exception ex) when (ex is UriFormatException or ArgumentException)
        {
            _logger.LogWarning(
                "[ProductSteamSearch.Search] Upstream error. Reason=invalid_base_url");
            throw new ApiException(PublicStatus.ServiceUnavailable, SanitisedMessages.NotConfigured);
        }

        if (string.IsNullOrWhiteSpace(_upstreamOptions.InternalToken))
        {
            _logger.LogWarning(
                "[ProductSteamSearch.Search] Upstream error. Reason=missing_internal_token");
            throw new ApiException(PublicStatus.ServiceUnavailable, SanitisedMessages.NotConfigured);
        }

        // ── 3. Request validation ──────────────────────────────────────
        // The upstream refuses an empty or over-long query with HTTP 422.
        // Checking here turns that into an immediate, actionable HTTP 400
        // instead of a round-trip that is certain to fail.
        ValidateRequest(request);

        var upstreamRequest = new SteamSearchUpstreamRequest { Query = request.Query.Trim() };
        var requestBody = JsonSerializer.Serialize(upstreamRequest, JsonOptions);

        // ── 4. Build the request ───────────────────────────────────────
        // A fresh message per request: it starts with no headers, so the
        // administrator's Authorization header cannot be forwarded by
        // accident. Only the service-to-service token is attached.
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(requestBody, Encoding.UTF8, "application/json"),
        };
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        httpRequest.Headers.Add("X-Internal-Token", _upstreamOptions.InternalToken);

        // Log only the non-sensitive parts of the request. The query text
        // itself is admin-supplied free text and is never logged.
        _logger.LogInformation(
            "[ProductSteamSearch.Search] Calling Python AI service. "
            + "Url={Url} QueryLength={QueryLength} RequestBytes={RequestBytes}",
            url,
            request.Query.Length,
            Encoding.UTF8.GetByteCount(requestBody));

        // ── 5. Send ────────────────────────────────────────────────────
        // The configured timeout is enforced with a linked token so that
        // it holds regardless of how the HttpClient was configured.
        var timeoutSeconds = _options.EffectiveTimeoutSeconds;
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        HttpResponseMessage response;
        try
        {
            // The timeout is enforced HERE, not only by the cancellation
            // token. A cancellation token alone is not a reliable deadline:
            // it only takes effect if the transport actually observes it,
            // and a handler that ignores it would keep the request
            // running to completion. Racing the send against an explicit
            // deadline guarantees the caller gets a prompt, sanitised
            // 504 no matter what the transport does.
            var sendTask = _httpClient.SendAsync(httpRequest, timeoutSource.Token);

            // A cancellation-aware sentinel. The transport may ignore the
            // token entirely, so the race below must be able to notice a
            // caller cancellation on its own. Without it, a caller that
            // goes away (a closed browser tab, a client timeout) would
            // wait out the whole upstream deadline and then be told the
            // upstream timed out — reporting a 504 to nobody, for the
            // full timeout window.
            var callerCancelled = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            using var cancellationRegistration = cancellationToken.Register(
                static state => ((TaskCompletionSource<bool>)state!).TrySetResult(true),
                callerCancelled);

            var completed = await Task.WhenAny(
                sendTask,
                callerCancelled.Task,
                Task.Delay(TimeSpan.FromSeconds(timeoutSeconds)));

            if (ReferenceEquals(completed, callerCancelled.Task))
            {
                // The caller cancelled. Propagate it as a cancellation so
                // the framework can end the request, rather than
                // reporting an upstream timeout that did not happen.
                timeoutSource.Cancel();
                _ = sendTask.ContinueWith(
                    t => { _ = t.Exception; },
                    TaskContinuationOptions.OnlyOnFaulted);

                throw new OperationCanceledException(cancellationToken);
            }

            if (!ReferenceEquals(completed, sendTask))
            {
                // Deadline reached. Cancel the in-flight request and
                // observe any later fault so it is never unobserved.
                timeoutSource.Cancel();
                _ = sendTask.ContinueWith(
                    t => { _ = t.Exception; },
                    TaskContinuationOptions.OnlyOnFaulted);

                _logger.LogWarning(
                    "[ProductSteamSearch.Search] Upstream call timed out. Url={Url}", url);
                throw new ApiException(PublicStatus.GatewayTimeout, SanitisedMessages.UpstreamTimeout);
            }

            response = await sendTask;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The caller cancelled. Re-throw so the framework returns
            // a standard client-cancelled response.
            throw;
        }
        catch (OperationCanceledException)
        {
            // The client's own timeout, or our linked timeout, fired.
            _logger.LogWarning(
                "[ProductSteamSearch.Search] Upstream call timed out. Url={Url}", url);
            throw new ApiException(PublicStatus.GatewayTimeout, SanitisedMessages.UpstreamTimeout);
        }
        catch (HttpRequestException ex)
        {
            // Connection refused, DNS failure, TLS error, etc. Never
            // include the SDK message in the response — it can include
            // host names and ports.
            _logger.LogWarning(ex,
                "[ProductSteamSearch.Search] Connection failure. Url={Url}", url);
            throw new ApiException(PublicStatus.ServiceUnavailable, SanitisedMessages.UpstreamUnreachable);
        }

        // Read the body once; do not log it.
        string responseBody;
        try
        {
            responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            _logger.LogWarning(ex,
                "[ProductSteamSearch.Search] Failed to read upstream response. Url={Url} Status={Status}",
                url, (int)response.StatusCode);
            response.Dispose();
            throw new ApiException(PublicStatus.BadGateway, SanitisedMessages.UpstreamInvalid);
        }

        // ── 6. Success ─────────────────────────────────────────────────
        if (response.IsSuccessStatusCode)
        {
            try
            {
                var success = JsonSerializer.Deserialize<SteamSearchUpstreamResponse>(
                    responseBody, JsonOptions);

                if (success is null || !IsValidSearchResult(success))
                {
                    _logger.LogWarning(
                        "[ProductSteamSearch.Search] Upstream returned empty or unparseable body. "
                        + "Url={Url} Status={Status}",
                        url, (int)response.StatusCode);
                    response.Dispose();
                    throw new ApiException(PublicStatus.BadGateway, SanitisedMessages.UpstreamInvalid);
                }

                _logger.LogInformation(
                    "[ProductSteamSearch.Search] Success. Url={Url} Status={Status} "
                    + "CandidateCount={CandidateCount} Total={Total}",
                    url,
                    (int)response.StatusCode,
                    success.CandidateCount,
                    success.Total);
                response.Dispose();
                return MapToPublicResponse(success);
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex,
                    "[ProductSteamSearch.Search] Upstream returned malformed JSON. Url={Url} Status={Status}",
                    url, (int)response.StatusCode);
                response.Dispose();
                throw new ApiException(PublicStatus.BadGateway, SanitisedMessages.UpstreamInvalid);
            }
        }

        // ── 7. Upstream error ──────────────────────────────────────────
        // The Python envelope is parsed only to classify the failure; the
        // original message is NEVER echoed back to the caller.
        var status = (int)response.StatusCode;
        var (code, message) = MapPythonError(status, responseBody);

        _logger.LogWarning(
            "[ProductSteamSearch.Search] Upstream error. Url={Url} Status={Status} Code={Code}",
            url, status, code);
        response.Dispose();
        throw new ApiException(code, message);
    }

    /// <summary>
    /// Build the absolute upstream URL from the configured base URL.
    /// </summary>
    /// <exception cref="UriFormatException">
    /// The base URL is not an absolute HTTP or HTTPS URI.
    /// </exception>
    private static string BuildRequestUrl(string baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new UriFormatException("Base URL is not configured.");
        }

        var trimmed = baseUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            throw new UriFormatException("Base URL is not an absolute URI.");
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new UriFormatException("Base URL must use HTTP or HTTPS.");
        }

        return $"{trimmed.TrimEnd('/')}{SearchRoutePath}";
    }

    /// <summary>
    /// Validate the admin-supplied request before any upstream call.
    /// </summary>
    /// <remarks>
    /// The query must be present, must not be blank, and must respect the
    /// upstream's length limit. Nothing is trimmed or truncated to make a
    /// value fit: a value that violates a limit is rejected outright.
    /// </remarks>
    /// <exception cref="ApiException">
    /// The query is missing, blank or over-long. The status is always 400.
    /// </exception>
    private static void ValidateRequest(AdminSteamSearchRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Query))
        {
            throw new ApiException(PublicStatus.BadRequest, SanitisedMessages.InvalidRequest);
        }

        if (request.Query.Trim().Length > SteamSearchLimits.MaxQueryLength)
        {
            throw new ApiException(PublicStatus.BadRequest, SanitisedMessages.InvalidRequest);
        }
    }

    /// <summary>
    /// Validate the shape of a deserialised upstream response.
    /// </summary>
    /// <remarks>
    /// A well-formed JSON document is not necessarily a usable response.
    /// The minimum bar is that the candidates list is present and that
    /// every candidate carries a positive App ID and a non-empty title.
    /// An empty candidate list is legitimate — it means Steam reported no
    /// usable match — and is therefore valid.
    /// </remarks>
    private static bool IsValidSearchResult(SteamSearchUpstreamResponse result)
    {
        // A missing "candidates" key means the body is not the contract we
        // expect — it is not the same thing as an explicit empty list,
        // which is a legitimate "no match" answer.
        if (result.Candidates is null)
        {
            return false;
        }

        foreach (var candidate in result.Candidates)
        {
            if (candidate is null)
            {
                return false;
            }

            if (candidate.AppId <= 0)
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(candidate.Name))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Project the upstream response onto the narrow public response.
    /// </summary>
    /// <remarks>
    /// This is the only place where the upstream shape becomes the public
    /// shape. The mapping is explicit and total: every public field is
    /// assigned here, so a field the upstream adds later cannot leak into
    /// the browser response by accident.
    /// </remarks>
    private static SteamSearchResponseDto MapToPublicResponse(SteamSearchUpstreamResponse upstream)
    {
        // The candidate list is non-null here: IsValidSearchResult has
        // already rejected a response that omits it.
        var candidates = new List<SteamSearchCandidateDto>(upstream.Candidates!.Count);
        foreach (var candidate in upstream.Candidates)
        {
            candidates.Add(new SteamSearchCandidateDto
            {
                AppId = candidate.AppId,
                Name = candidate.Name,
                Type = candidate.Type,
                TinyImage = candidate.TinyImage,
            });
        }

        return new SteamSearchResponseDto
        {
            Total = upstream.Total,
            CandidateCount = upstream.CandidateCount,
            InvalidCount = upstream.InvalidCount,
            TruncatedCount = upstream.TruncatedCount,
            Candidates = candidates,
        };
    }

    /// <summary>
    /// Map a documented Python failure mode to a .NET (code, message)
    /// pair. The Python envelope's <c>code</c> is read for classification
    /// and logging only — the public message is always taken from
    /// <see cref="SanitisedMessages"/>.
    /// </summary>
    /// <remarks>
    /// The Python <c>code</c> is preferred over the bare status code
    /// wherever the two are ambiguous, because Python distinguishes two
    /// 429s that the admin must be able to tell apart: the service's own
    /// repeated-query cooldown and Steam's upstream rate limit.
    /// </remarks>
    private static (int status, string message) MapPythonError(
        int status,
        string responseBody)
    {
        // Best-effort parse. We never throw on a malformed envelope;
        // a malformed envelope just means we treat the response as
        // a generic upstream failure.
        string? envelopeCode = null;
        if (!string.IsNullOrWhiteSpace(responseBody))
        {
            try
            {
                var envelope = JsonSerializer.Deserialize<SteamSearchUpstreamErrorEnvelope>(
                    responseBody, JsonOptions);
                envelopeCode = envelope?.Code;
            }
            catch (JsonException)
            {
                // Ignore: fall through to the default mapping.
            }
        }

        // 422 — Python validation rejected the query. Surface as 400 to
        // the admin so they can fix the form. (422 is also valid; 400
        // matches the existing admin product validation pattern in this
        // codebase, and is what the AI description service already does.)
        if (status == (int)HttpStatusCode.UnprocessableEntity)
        {
            return (PublicStatus.BadRequest, SanitisedMessages.InvalidRequest);
        }

        // 429 — two distinct causes, told apart by the upstream code.
        //   * steam_search_cooldown: the service's own repeated-query
        //     guard. The admin should wait a couple of seconds.
        //   * steam_rate_limited: Steam itself is throttling us.
        // Both are 429, because both mean "come back shortly", but the
        // messages differ so the admin knows whether to wait seconds or
        // minutes.
        if (status == (int)HttpStatusCode.TooManyRequests)
        {
            if (envelopeCode == SteamSearchErrorCodes.SearchCooldown)
            {
                return (PublicStatus.TooManyRequests, SanitisedMessages.Cooldown);
            }

            return (PublicStatus.TooManyRequests, SanitisedMessages.UpstreamRateLimited);
        }

        // 503 — steam_search_disabled: the Steam feature is switched off
        // in the Python service. The .NET side cannot and does not
        // override it, so the condition is surfaced as-is.
        if (status == (int)HttpStatusCode.ServiceUnavailable)
        {
            if (envelopeCode == SteamSearchErrorCodes.FeatureDisabled)
            {
                return (PublicStatus.ServiceUnavailable, SanitisedMessages.UpstreamFeatureDisabled);
            }

            return (PublicStatus.ServiceUnavailable, SanitisedMessages.NotConfigured);
        }

        // 401 — Python rejects the token. This is a server-side
        // misconfiguration; the .NET caller did nothing wrong. 502.
        if (status == (int)HttpStatusCode.Unauthorized)
        {
            return (PublicStatus.BadGateway, SanitisedMessages.NotConfigured);
        }

        // 500 — Python's internal_token_not_configured.
        if (status == (int)HttpStatusCode.InternalServerError)
        {
            return (PublicStatus.BadGateway, SanitisedMessages.NotConfigured);
        }

        // 502 — steam_search_unavailable: the upstream failed.
        if (status == (int)HttpStatusCode.BadGateway)
        {
            return (PublicStatus.BadGateway, SanitisedMessages.UpstreamInvalid);
        }

        // 504 — provider_timeout style upstream timeout.
        if (status == (int)HttpStatusCode.GatewayTimeout)
        {
            return (PublicStatus.GatewayTimeout, SanitisedMessages.UpstreamTimeout);
        }

        // Anything else: treat as upstream unavailability. An arbitrary
        // upstream status code is never passed through to the browser.
        return (PublicStatus.BadGateway, SanitisedMessages.UpstreamInvalid);
    }
}
