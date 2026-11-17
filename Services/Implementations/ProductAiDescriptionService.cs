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
/// HTTP client wrapper for the HotWaterGas_AI Python service, translation
/// endpoint (<c>POST /internal/descriptions/generate</c>).
/// </summary>
/// <remarks>
/// <para>
/// <b>One AI implementation.</b> This type is the single AI description
/// generation integration. It calls the canonical Python translation
/// route and produces the canonical translation response.
/// </para>
/// <para>
/// <b>The shared connection.</b> The upstream base URL and the internal
/// token come from <see cref="ProductAiDescriptionOptions"/>, the neutral
/// model bound to the canonical <c>Ai:Service</c> section. That is the
/// same connection the Steam Store Search uses, because both address the
/// same Python service. The legacy sections are resolved into that single
/// binding by <see cref="ProductAiDescriptionOptionsSetup"/>, so the
/// service itself reads one options object and never has to know which
/// section a value came from.
/// </para>
/// <para>
/// <b>Construction never throws.</b> This type does
/// not validate its configuration in the constructor. The integration
/// is optional and disabled by default, and a backend that has never been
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
///     <see cref="ProductAiDescriptionOptions.EffectiveTimeoutSeconds"/>,
///     and an explicit deadline is enforced around the send so a
///     transport that ignores cancellation still yields a prompt 504.</item>
///   <item>The response body is read into memory and discarded after
///     parsing so it never lands in the logger.</item>
///   <item>Every error path raises <see cref="ApiException"/> with a
///     canned, sanitised message. No Python stack traces, no raw HTTP
///     response bodies, no token, no internal URL ever crosses this
///     boundary back to the .NET caller.</item>
///   <item>Nothing is written to the database. The translation is
///     returned for human review.</item>
/// </list>
/// </remarks>
public class ProductAiDescriptionService : IProductAiDescriptionGenerator
{
    /// <summary>
    /// Canned, sanitised messages for every public-facing error path.
    /// </summary>
    /// <remarks>
    /// The messages themselves live in <see cref="AiErrorMessages"/> so
    /// that the controller and this service can never drift apart. The
    /// aliases below keep the call sites short and readable.
    /// </remarks>
    private static class SanitisedMessages
    {
        public const string FeatureDisabled = AiErrorMessages.FeatureDisabled;
        public const string NotConfigured = AiErrorMessages.NotConfigured;
        public const string InvalidRequest = AiErrorMessages.InvalidRequest;
        public const string UpstreamUnreachable = AiErrorMessages.UpstreamUnreachable;
        public const string UpstreamTimeout = AiErrorMessages.UpstreamTimeout;
        public const string UpstreamRateLimited = AiErrorMessages.UpstreamRateLimited;
        public const string UpstreamUnavailable = AiErrorMessages.UpstreamUnavailable;
        public const string UpstreamInvalid = AiErrorMessages.UpstreamInvalid;
        public const string UpstreamIdentityMismatch = AiErrorMessages.UpstreamIdentityMismatch;
        public const string UpstreamRetrievalFailed = AiErrorMessages.UpstreamRetrievalFailed;
        public const string UpstreamRequestTooLarge = AiErrorMessages.UpstreamRequestTooLarge;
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
        public const int Conflict = 409;
        public const int NotFound = 404;
        public const int PayloadTooLarge = 413;
    }

    /// <summary>
    /// The Python translation route path, appended to the configured base URL.
    /// The path is fixed; no caller input reaches it.
    /// </summary>
    private const string RoutePath = "/internal/descriptions/generate";

    /// <summary>
    /// Python emits snake_case; the .NET DTOs use PascalCase. The default
    /// web policy already maps camelCase, but Python uses full snake_case
    /// ("product_name", "system_requirements"), so we need a snake_case
    /// naming policy for the outbound request and a matching one for the
    /// inbound response.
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
    private readonly ProductAiDescriptionOptions _options;
    private readonly ILogger<ProductAiDescriptionService> _logger;

    /// <summary>
    /// Construct the service.
    /// </summary>
    /// <remarks>
    /// This constructor deliberately performs <b>no</b> configuration
    /// validation. The integration is optional and disabled by
    /// default; throwing here would prevent a backend with no AI
    /// configuration from starting, and would prevent the service from
    /// being resolved at all. Configuration problems surface as a
    /// controlled HTTP 503 when a request is actually made.
    /// </remarks>
    /// <param name="httpClient">The typed <see cref="HttpClient"/>.</param>
    /// <param name="options">
    /// The shared AI service options, bound to the canonical
    /// <c>Ai:Service</c> section. The legacy sections are already
    /// resolved into this single object by
    /// <see cref="ProductAiDescriptionOptionsSetup"/>.
    /// </param>
    /// <param name="logger">The logger.</param>
    public ProductAiDescriptionService(
        HttpClient httpClient,
        IOptions<ProductAiDescriptionOptions> options,
        ILogger<ProductAiDescriptionService> logger)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public async Task<AiDescriptionTranslationResponse> GenerateDescriptionAsync(
        AdminAiGenerateDescriptionRequest request,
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
                "[ProductAi.Generate] Skipped: feature disabled.");
            throw Failure(TransportFailureKind.FeatureDisabled);
        }

        // ── 2. Required configuration ──────────────────────────────────
        // Validated here, at request time, so that a misconfigured
        // deployment fails closed with a sanitised error instead of
        // throwing during construction or startup.
        string url;
        try
        {
            url = BuildRequestUrl(EffectiveBaseUrl());
        }
        catch (Exception ex) when (ex is UriFormatException or ArgumentException)
        {
            _logger.LogWarning(
                "[ProductAi.Generate] Upstream error. Reason=invalid_base_url");
            throw Failure(TransportFailureKind.NotConfigured);
        }

        var token = EffectiveInternalToken();
        if (string.IsNullOrWhiteSpace(token))
        {
            _logger.LogWarning(
                "[ProductAi.Generate] Upstream error. Reason=missing_internal_token");
            throw Failure(TransportFailureKind.NotConfigured);
        }

        // ── 3. Request validation ──────────────────────────────────────
        // The upstream refuses an oversized or under-specified payload.
        // Checking here turns those failures into an immediate, actionable
        // HTTP 400 instead of a round-trip that is certain to fail.
        ValidateRequest(request);

        var requestBody = JsonSerializer.Serialize(request, JsonOptions);
        var requestBytes = Encoding.UTF8.GetByteCount(requestBody);

        if (requestBytes > AiLimits.MaxRequestBytes)
        {
            _logger.LogWarning(
                "[ProductAi.Generate] Request rejected. Reason=request_too_large "
                + "RequestBytes={RequestBytes} Limit={Limit}",
                requestBytes, AiLimits.MaxRequestBytes);
            throw Failure(TransportFailureKind.RequestTooLarge);
        }

        // ── 4. Build the request ───────────────────────────────────────
        // A fresh message per request: it starts with no headers, so the
        // administrator's Authorization header cannot be forwarded by
        // accident. Only the service-to-service token is attached.
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(requestBody, Encoding.UTF8, "application/json"),
        };
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        httpRequest.Headers.Add("X-Internal-Token", token);

        // Log only the non-sensitive parts of the request.
        _logger.LogInformation(
            "[ProductAi.Generate] Calling Python AI service. "
            + "Url={Url} ProductNameLength={ProductNameLength} RequestBytes={RequestBytes} "
            + "HasSteamAppId={HasSteamAppId}",
            url,
            request.ProductName?.Length ?? 0,
            requestBytes,
            request.SteamAppId.HasValue);

        // ── 5. Send ────────────────────────────────────────────────────
        // The configured timeout is enforced with a linked token so that
        // it holds regardless of how the HttpClient was configured.
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(TimeSpan.FromSeconds(_options.EffectiveTimeoutSeconds));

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
                Task.Delay(TimeSpan.FromSeconds(_options.EffectiveTimeoutSeconds)));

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
                    "[ProductAi.Generate] Upstream call timed out. Url={Url}", url);
                throw Failure(TransportFailureKind.Timeout);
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
                "[ProductAi.Generate] Upstream call timed out. Url={Url}", url);
            throw Failure(TransportFailureKind.Timeout);
        }
        catch (HttpRequestException ex)
        {
            // Connection refused, DNS failure, TLS error, etc. Never
            // include the SDK message in the response — it can include
            // host names and ports.
            _logger.LogWarning(ex,
                "[ProductAi.Generate] Connection failure. Url={Url}", url);
            throw Failure(TransportFailureKind.ConnectionFailure);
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
                "[ProductAi.Generate] Failed to read upstream response. Url={Url} Status={Status}",
                url, (int)response.StatusCode);
            response.Dispose();
            throw Failure(TransportFailureKind.ResponseUnreadable);
        }

        // ── 6. Success ─────────────────────────────────────────────────
        if (response.IsSuccessStatusCode)
        {
            try
            {
                var success = JsonSerializer.Deserialize<AiDescriptionTranslationResponse>(
                    responseBody, JsonOptions);

                if (success is null || !IsValidTranslation(success))
                {
                    _logger.LogWarning(
                        "[ProductAi.Generate] Upstream returned empty or unparseable body. "
                        + "Url={Url} Status={Status}",
                        url, (int)response.StatusCode);
                    response.Dispose();
                    throw Failure(TransportFailureKind.InvalidResponse);
                }

                _logger.LogInformation(
                    "[ProductAi.Generate] Success. Url={Url} Status={Status} ModelId={ModelId} "
                    + "WordCount={WordCount} WithinTargetRange={WithinTargetRange} "
                    + "WarningCount={WarningCount} EvidenceCount={EvidenceCount} "
                    + "SourceTruncated={SourceTruncated}",
                    url,
                    (int)response.StatusCode,
                    success.Model?.ModelId,
                    success.Description?.WordCount,
                    success.Description?.WithinTargetRange,
                    success.Warnings?.Count ?? 0,
                    success.Evidence?.Count ?? 0,
                    success.DescriptionSource?.Truncated);
                response.Dispose();
                return success;
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex,
                    "[ProductAi.Generate] Upstream returned malformed JSON. Url={Url} Status={Status}",
                    url, (int)response.StatusCode);
                response.Dispose();
                throw Failure(TransportFailureKind.InvalidResponse);
            }
        }

        // ── 7. Upstream error ──────────────────────────────────────────
        // The Python envelope is parsed only to classify the failure; the
        // original message is NEVER echoed back to the caller.
        var status = (int)response.StatusCode;
        var failure = AiUpstreamFailureClassifier.ClassifyFromBody(status, responseBody);

        _logger.LogWarning(
            "[ProductAi.Generate] Upstream error. Url={Url} Status={Status} Code={Code} Retryable={Retryable}",
            url, status, failure.ErrorCode, failure.IsRetryable);
        response.Dispose();

        // The status and the message are byte-identical to the historical
        // mapping. Only the job-level classification is added, so the
        // public HTTP behaviour is unchanged while the worker gains the
        // retryable flag it needs.
        throw new ApiException(failure.Status, failure.Message, failure.ErrorCode, failure.IsRetryable);
    }

    /// <summary>
    /// Builds a failure from a transport-level classification.
    /// </summary>
    /// <param name="kind">Which transport-level failure was observed.</param>
    /// <returns>The failure, carrying its status, message, error code and
    /// retryable flag.</returns>
    /// <remarks>
    /// The status and the message come from the classifier, so the public
    /// HTTP surface is identical to the historical mapping. The error code
    /// and the retryable flag are additional: they are what lets the
    /// asynchronous worker decide whether the failed job may be retried.
    /// </remarks>
    private static ApiException Failure(TransportFailureKind kind)
    {
        var failure = AiUpstreamFailureClassifier.ClassifyTransportFailure(kind);

        return new ApiException(
            failure.Status,
            failure.Message,
            failure.ErrorCode,
            failure.IsRetryable);
    }

    /// <inheritdoc />
    /// <remarks>
    /// This is the reusable, HTTP-free classification helper. It performs
    /// no I/O: the caller supplies the status and the envelope's code
    /// that it has already observed, and receives the stable job error
    /// code and the explicit retryable flag.
    /// <para>
    /// The worker uses it to classify a failure it observed itself — a
    /// transport failure, for example — identically to one the upstream
    /// reported in its error envelope. The classification logic lives in
    /// exactly one place, <see cref="AiUpstreamFailureClassifier"/>, so
    /// the two paths cannot drift apart.
    /// </para>
    /// </remarks>
    public AiUpstreamFailure ClassifyFailure(int status, string? envelopeCode) =>
        AiUpstreamFailureClassifier.ClassifyFromCode(status, envelopeCode);

    /// <summary>
    /// The base URL actually used.
    /// </summary>
    /// <remarks>
    /// The legacy-section fallback is already applied by
    /// <see cref="ProductAiDescriptionOptionsSetup"/>, so this is simply
    /// the resolved value of the single shared options object.
    /// </remarks>
    private string EffectiveBaseUrl() => _options.BaseUrl;

    /// <summary>
    /// The internal token actually used.
    /// </summary>
    /// <remarks>
    /// The legacy-section fallback is already applied by
    /// <see cref="ProductAiDescriptionOptionsSetup"/>, so this is simply
    /// the resolved value of the single shared options object.
    /// </remarks>
    private string EffectiveInternalToken() => _options.InternalToken;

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

        return $"{trimmed.TrimEnd('/')}{RoutePath}";
    }

    /// <summary>
    /// Validate the admin-supplied request before any upstream call.
    /// </summary>
    /// <remarks>
    /// The checks mirror the Python contract's own rules: the product
    /// name is required and must not be blank, and the Steam App ID must
    /// be a positive integer in range. Nothing is trimmed or truncated to
    /// make a value fit — a value that violates a limit is rejected
    /// outright.
    /// </remarks>
    /// <exception cref="ApiException">
    /// The request is missing its required product name or violates a
    /// documented limit. The status is always 400.
    /// </exception>
    private static void ValidateRequest(AdminAiGenerateDescriptionRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ProductName))
        {
            throw Failure(TransportFailureKind.InvalidRequest);
        }

        if (request.ProductName.Length > AiLimits.MaxProductNameLength)
        {
            throw Failure(TransportFailureKind.InvalidRequest);
        }

        if (request.SteamAppId is int appId
            && (appId < AiLimits.MinSteamAppId || appId > AiLimits.MaxSteamAppId))
        {
            throw Failure(TransportFailureKind.InvalidRequest);
        }
    }

    /// <summary>
    /// Validate the shape of a deserialised translation.
    /// </summary>
    /// <remarks>
    /// A well-formed JSON document is not necessarily a usable
    /// translation. The minimum bar is a schema version and a non-empty
    /// description text. The .NET layer never promotes the description to
    /// <c>verified</c>: a translation is not a checked fact, and the
    /// upstream contract says so.
    /// </remarks>
    private static bool IsValidTranslation(AiDescriptionTranslationResponse translation)
    {
        if (string.IsNullOrWhiteSpace(translation.SchemaVersion))
        {
            return false;
        }

        if (translation.Description is null || string.IsNullOrWhiteSpace(translation.Description.Text))
        {
            return false;
        }

        return true;
    }
}
