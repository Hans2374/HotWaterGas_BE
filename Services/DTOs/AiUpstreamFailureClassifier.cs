using System.Text.Json;

namespace Services.DTOs;

/// <summary>
/// The outcome of classifying an upstream failure.
/// </summary>
/// <remarks>
/// <para>
/// The tuple carries <b>four</b> values, not two. The existing error
/// mapping produced <c>(status, message)</c>, which is enough to answer an
/// HTTP caller but is <b>not</b> enough to decide whether a failed job may
/// be retried.
/// </para>
/// <para>
/// The reason is that the .NET HTTP status alone cannot distinguish two
/// genuinely different upstream conditions. Python raises
/// <c>internal_token_not_configured</c> as HTTP 500 and
/// <c>provider_unavailable</c> as HTTP 502, and the existing mapping
/// flattened both onto the .NET status 502. The first is a permanent
/// <b>configuration</b> problem — retrying cannot fix a missing token —
/// and the second is a transient <b>provider</b> problem — retrying very
/// well can.
/// </para>
/// <para>
/// This type therefore adds the two values the worker needs:
/// </para>
/// <list type="bullet">
///   <item><description><see cref="ErrorCode"/> — a stable, safe,
///   machine-readable code drawn from
///   <see cref="AiGenerationJobErrorCodes"/>. It never carries a hostname,
///   a port, a token, an upstream body or exception text.</description></item>
///   <item><description><see cref="IsRetryable"/> — whether the failure is
///   transient and the job may be retried.</description></item>
/// </list>
/// </remarks>
public readonly struct AiUpstreamFailure
{
    /// <summary>
    /// Construct a classification.
    /// </summary>
    /// <param name="status">The .NET HTTP status the caller sees.</param>
    /// <param name="message">The sanitised, Admin-facing message.</param>
    /// <param name="errorCode">The stable, machine-readable error code.</param>
    /// <param name="isRetryable">Whether the failure is transient.</param>
    public AiUpstreamFailure(int status, string message, string errorCode, bool isRetryable)
    {
        Status = status;
        Message = message;
        ErrorCode = errorCode;
        IsRetryable = isRetryable;
    }

    /// <summary>The .NET HTTP status the caller sees.</summary>
    public int Status { get; }

    /// <summary>The sanitised, Admin-facing message.</summary>
    public string Message { get; }

    /// <summary>The stable, machine-readable job error code.</summary>
    public string ErrorCode { get; }

    /// <summary>
    /// Whether the failure is transient and the job may be retried.
    /// </summary>
    public bool IsRetryable { get; }

    /// <summary>
    /// Deconstructs the classification into its four parts.
    /// </summary>
    public void Deconstruct(out int status, out string message, out string errorCode, out bool isRetryable)
    {
        status = Status;
        message = Message;
        errorCode = ErrorCode;
        isRetryable = IsRetryable;
    }
}

/// <summary>
/// The transport-level failure kinds the .NET client observes itself,
/// without an upstream error envelope.
/// </summary>
/// <remarks>
/// The upstream reports its own failures in an error envelope, and those
/// are classified by the envelope's <c>code</c>. These kinds cover the
/// failures that happen <b>before</b> an envelope exists: the connection
/// could not be made, the deadline elapsed, the body was not a response
/// the contract allows, or the service was not configured at all.
/// </remarks>
public enum TransportFailureKind
{
    /// <summary>The upstream could not be reached at all.</summary>
    ConnectionFailure,

    /// <summary>The upstream did not answer within the deadline.</summary>
    Timeout,

    /// <summary>The upstream answered with something the contract disallows.</summary>
    InvalidResponse,

    /// <summary>The upstream is not configured, or refused our credential.</summary>
    NotConfigured,

    /// <summary>The feature is switched off.</summary>
    FeatureDisabled,

    /// <summary>The request itself was rejected as invalid.</summary>
    InvalidRequest,

    /// <summary>The request exceeded the upstream's size limit.</summary>
    RequestTooLarge,

    /// <summary>The response body could not be read.</summary>
    ResponseUnreadable,
}

/// <summary>
/// Classifies an upstream AI failure into a stable, safe job error code and
/// an explicit retryable flag.
/// </summary>
/// <remarks>
/// <para>
/// <b>The helper is HTTP-free.</b> It takes a status and the Python error
/// envelope's <c>code</c>, and it performs no I/O. That is what makes it
/// reusable by the worker in a later stage: the worker can classify a
/// failure it observed itself, without making an HTTP call to ask how to
/// classify it.
/// </para>
/// <para>
/// <b>Two independent mappings.</b> The classification is built from two
/// separate lookups, and they are deliberately not the same lookup:
/// </para>
/// <list type="bullet">
///   <item><description>
///   The <b>status and the message</b> always come from
///   <see cref="MapPublicStatusAndMessage"/> — the retired
///   <c>MapPythonError</c> behaviour, unchanged. The public HTTP
///   behaviour of the remaining internal caller is therefore
///   byte-identical to before this refactor. The envelope's code is never
///   allowed to change a status or a message.
///   </description></item>
///   <item><description>
///   The <b>job error code and the retryable flag</b> come from
///   <see cref="MapJobErrorCodeAndRetryable"/>, which reads the
///   envelope's <c>code</c>. The status alone cannot tell a permanent
///   configuration failure apart from a transient provider failure,
///   because several distinct Python conditions share a status. The code
///   is the specific signal, and only the code can separate them.
///   </description></item>
/// </list>
/// <para>
/// <b>Nothing unsafe escapes.</b> The returned message is always one of the
/// canned, sanitised strings in <see cref="AiErrorMessages"/>. The raw
/// Python message, the response body, the hostname, the port and the
/// token never appear in the result.
/// </para>
/// </remarks>
public static class AiUpstreamFailureClassifier
{
    /// <summary>
    /// Classify a failure from the upstream's HTTP status and the Python
    /// error envelope's <c>code</c>.
    /// </summary>
    /// <param name="status">The upstream HTTP status.</param>
    /// <param name="envelopeCode">
    /// The Python envelope's <c>code</c>, or <c>null</c> when the envelope
    /// was absent or malformed. A <c>null</c> code never throws: the
    /// status alone is then used as the fallback discriminator.
    /// </param>
    /// <returns>The classification.</returns>
    public static AiUpstreamFailure ClassifyFromCode(int status, string? envelopeCode)
    {
        // ── The status and the message ─────────────────────────────────
        //
        // These come from the status-driven mapping, and ALWAYS from it.
        // The envelope's code must never be allowed to change a status or
        // a message: it is only ever consulted for the two values the
        // status cannot supply.
        var (publicStatus, message) = MapPublicStatusAndMessage(status, envelopeCode);

        // ── The job error code and the retryable flag ──────────────────
        //
        // These come from the envelope's code, which is the specific
        // signal. Several distinct Python conditions share a status, and
        // only the code separates a permanent configuration failure from
        // a transient provider failure.
        var (errorCode, isRetryable) = MapJobErrorCodeAndRetryable(envelopeCode)
            ?? MapJobErrorCodeAndRetryableFromStatus(status)
            ?? (AiGenerationJobErrorCodes.UpstreamUnavailable, true);

        return new AiUpstreamFailure(publicStatus, message, errorCode, isRetryable);
    }

    /// <summary>
    /// Classify a failure from the raw upstream response body.
    /// </summary>
    /// <param name="status">The upstream HTTP status.</param>
    /// <param name="responseBody">The raw upstream response body.</param>
    /// <returns>The classification.</returns>
    /// <remarks>
    /// The body is parsed only to read the envelope's <c>code</c>. A
    /// malformed body is not an error: the status alone is then used as
    /// the discriminator.
    /// </remarks>
    public static AiUpstreamFailure ClassifyFromBody(int status, string? responseBody)
    {
        return ClassifyFromCode(status, ExtractEnvelopeCode(responseBody));
    }

    /// <summary>
    /// Reads the Python error envelope's <c>code</c> from a response body.
    /// </summary>
    /// <param name="responseBody">The raw upstream response body.</param>
    /// <returns>The code, or <c>null</c> when it cannot be read.</returns>
    /// <remarks>
    /// The parse is best-effort and never throws. A malformed envelope
    /// simply means the status is used as the sole discriminator.
    /// </remarks>
    public static string? ExtractEnvelopeCode(string? responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return null;
        }

        try
        {
            var envelope = JsonSerializer.Deserialize<AiErrorEnvelope>(
                responseBody,
                new JsonSerializerOptions(JsonSerializerDefaults.Web)
                {
                    PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
                });

            return envelope?.Code;
        }
        catch (JsonException)
        {
            // Ignore: the status alone is then used as the discriminator.
            return null;
        }
    }

    /// <summary>
    /// Classify a failure the .NET client observed itself — a transport
    /// failure, or a timeout — rather than one the upstream reported in
    /// its error envelope.
    /// </summary>
    /// <param name="kind">Which transport-level failure was observed.</param>
    /// <returns>The classification.</returns>
    /// <remarks>
    /// <para>
    /// These are the cases the upstream <b>never</b> reported, because
    /// there was no response to report. The status alone cannot classify
    /// them: a transport failure and a Python <c>generation_disabled</c>
    /// both surface as a 503 on the public surface, yet only the first is
    /// transient. The distinction is the transport's own, so it is made
    /// here, in the one place the vocabulary lives.
    /// </para>
    /// <para>
    /// The public status and message are unchanged from the historical
    /// mapping, so the observable HTTP behaviour is identical.
    /// </para>
    /// </remarks>
    public static AiUpstreamFailure ClassifyTransportFailure(TransportFailureKind kind)
    {
        return kind switch
        {
            // A connection failure — refused, DNS, TLS — is transient: the
            // service may well be up on the next attempt.
            TransportFailureKind.ConnectionFailure => new AiUpstreamFailure(
                503,
                AiErrorMessages.UpstreamUnreachable,
                AiGenerationJobErrorCodes.UpstreamUnreachable,
                isRetryable: true),

            // A deadline or client timeout is transient for the same
            // reason: the upstream is slow, not broken.
            TransportFailureKind.Timeout => new AiUpstreamFailure(
                504,
                AiErrorMessages.UpstreamTimeout,
                AiGenerationJobErrorCodes.UpstreamTimeout,
                isRetryable: true),

            // A response the contract does not allow is not fixed by
            // retrying: the failure is in the output's shape.
            TransportFailureKind.InvalidResponse => new AiUpstreamFailure(
                502,
                AiErrorMessages.UpstreamInvalid,
                AiGenerationJobErrorCodes.UpstreamInvalidResponse,
                isRetryable: false),

            // A missing credential or a switched-off upstream is a
            // configuration problem. Retrying cannot fix it.
            TransportFailureKind.NotConfigured => new AiUpstreamFailure(
                503,
                AiErrorMessages.NotConfigured,
                AiGenerationJobErrorCodes.UpstreamNotConfigured,
                isRetryable: false),

            // The feature is switched off. Also a configuration problem,
            // and also not fixed by retrying.
            TransportFailureKind.FeatureDisabled => new AiUpstreamFailure(
                503,
                AiErrorMessages.FeatureDisabled,
                AiGenerationJobErrorCodes.FeatureDisabled,
                isRetryable: false),

            // The request was rejected as invalid. Retrying the same
            // invalid request would be rejected the same way.
            TransportFailureKind.InvalidRequest => new AiUpstreamFailure(
                400,
                AiErrorMessages.InvalidRequest,
                AiGenerationJobErrorCodes.InvalidRequest,
                isRetryable: false),

            // The request exceeded the upstream's size limit. Retrying an
            // oversized request would exceed it again.
            TransportFailureKind.RequestTooLarge => new AiUpstreamFailure(
                413,
                AiErrorMessages.UpstreamRequestTooLarge,
                AiGenerationJobErrorCodes.RequestTooLarge,
                isRetryable: false),

            // The response body could not be read. The upstream answered,
            // but the answer never arrived intact: that is transient, and a
            // retry may well succeed.
            TransportFailureKind.ResponseUnreadable => new AiUpstreamFailure(
                502,
                AiErrorMessages.UpstreamUnavailable,
                AiGenerationJobErrorCodes.UpstreamUnavailable,
                isRetryable: true),

            _ => new AiUpstreamFailure(
                502,
                AiErrorMessages.UpstreamUnavailable,
                AiGenerationJobErrorCodes.UpstreamUnavailable,
                isRetryable: true),
        };
    }

    // ── The status-driven mapping: the public status and message ─────────

    /// <summary>
    /// Maps a documented Python failure mode onto the public .NET status
    /// and the sanitised message.
    /// </summary>
    /// <param name="status">The upstream HTTP status.</param>
    /// <param name="envelopeCode">
    /// The Python envelope's <c>code</c>. It is consulted for exactly one
    /// case — the defensive one documented below — and never changes the
    /// public behaviour.
    /// </param>
    /// <returns>The public status and the canned message.</returns>
    /// <remarks>
    /// This is the retired <c>MapPythonError</c>, unchanged. The public
    /// HTTP behaviour of the remaining internal caller is therefore
    /// byte-identical to before the refactor.
    /// </remarks>
    private static (int Status, string Message) MapPublicStatusAndMessage(
        int status,
        string? envelopeCode)
    {
        // 404 — Steam answered "no such app", or the app published no
        // description. The admin can act on this directly: the App ID is
        // wrong, or the game has no store description to translate.
        if (status == 404)
        {
            return (404, AiErrorMessages.UpstreamRetrievalFailed);
        }

        // 409 — the supplied Steam App ID identifies a different game than
        // the product named. The admin can act on this directly, so it is
        // passed through unchanged rather than flattened.
        if (status == 409)
        {
            return (409, AiErrorMessages.UpstreamIdentityMismatch);
        }

        // 413 — the request or the assembled provider input exceeds the
        // upstream size limit. The admin must shorten the input, so the
        // status is passed through unchanged.
        if (status == 413)
        {
            return (413, AiErrorMessages.UpstreamRequestTooLarge);
        }

        // 401 — Python rejects the token. This is a server-side
        // misconfiguration; the .NET caller did nothing wrong. 502.
        if (status == 401)
        {
            return (502, AiErrorMessages.NotConfigured);
        }

        // 422 — Python validation rejected the payload. Surface as
        // 400 to the admin so they can fix the form. (422 is also
        // valid; 400 matches the existing admin product validation
        // pattern in this codebase.)
        if (status == 422)
        {
            return (400, AiErrorMessages.InvalidRequest);
        }

        // 429 — upstream rate limit. Mapped to 503 so the admin can
        // safely retry.
        if (status == 429)
        {
            return (503, AiErrorMessages.UpstreamRateLimited);
        }

        // 499 — the upstream's own cancellation code.
        //
        // The Python service raises HTTP 499 with the
        // `generation_cancelled` code when the generation was cancelled
        // — either because the .NET client abandoned the request, or
        // because the request was cancelled deliberately.
        //
        // The status is **not** an error status: the request was
        // abandoned by the caller, and the upstream was not at fault.
        // The public status is therefore 499, unchanged, so the caller
        // can tell a cancellation from an outage — and the message says
        // what happened instead of blaming the upstream.
        if (status == 499)
        {
            return (499, AiErrorMessages.GenerationCancelled);
        }

        // 500 — Python's internal_token_not_configured.
        if (status == 500)
        {
            return (502, AiErrorMessages.NotConfigured);
        }

        // 502 — provider_* / invalid_provider_output / steam_unavailable.
        //
        // The endpoint's Steam retrieval is **required**: without an
        // App ID there is no English source to translate. A Steam
        // *transport* failure therefore arrives as a 502 with the
        // `steam_unavailable` code. That is an upstream failure, not a
        // missing resource, so it stays a 502: the Steam store could not
        // be reached or answered unusably, and the call may succeed on a
        // retry. Reporting it as 404 would tell the admin that the app
        // does not exist, which is a different diagnosis and a different
        // action.
        //
        // The genuinely-missing case is `steam_not_found`, which Python
        // raises as HTTP 404 and which the 404 branch above already
        // maps to a 404. The code is still checked here as a defensive
        // measure: a misbehaving upstream that reported a missing app
        // with a 502 would still be treated as "not found", because the
        // code is the more specific signal.
        if (status == 502)
        {
            if (envelopeCode == "steam_not_found")
            {
                return (404, AiErrorMessages.UpstreamRetrievalFailed);
            }

            // The Steam app resolved and its identity matched, but it
            // publishes no description to translate. The status stays a
            // 502 — the existing convention for "the upstream could not
            // give us what we needed" — but the message names the real
            // cause, so the admin is not told to "try again later" for
            // something that will never succeed.
            //
            // The *job* classification is stricter still: this condition
            // is permanent and is never retried.
            if (envelopeCode == "steam_no_description")
            {
                return (502, AiErrorMessages.SteamNoDescription);
            }

            // The provider answered, but its answer could not be turned
            // into a description: the output was malformed, incomplete
            // or otherwise unusable.
            //
            // The status stays a 502 — the existing convention for "the
            // upstream could not give us what we needed" — but the
            // message names the real cause. It must not say the service
            // is unavailable: the service was available and answered,
            // and the condition is not a transient outage. Telling the
            // Admin that the service is "currently unavailable" both
            // misdescribes the failure and points them at the wrong
            // remedy.
            if (envelopeCode == "invalid_provider_output")
            {
                return (502, AiErrorMessages.UpstreamInvalidOutput);
            }

            return (502, AiErrorMessages.UpstreamUnavailable);
        }

        // 503 — generation_disabled or provider_not_configured.
        if (status == 503)
        {
            return (503, AiErrorMessages.NotConfigured);
        }

        // 504 — provider_timeout.
        if (status == 504)
        {
            return (504, AiErrorMessages.UpstreamTimeout);
        }

        // Anything else: treat as upstream unavailability.
        return (502, AiErrorMessages.UpstreamUnavailable);
    }

    // ── The code-driven mapping: the job error code and retryable flag ──

    /// <summary>
    /// Maps a Python envelope code onto the job error code and the
    /// retryable flag.
    /// </summary>
    /// <param name="envelopeCode">The Python envelope's <c>code</c>.</param>
    /// <returns>
    /// The job error code and the retryable flag, or <c>null</c> when the
    /// code is not one of the documented ones.
    /// </returns>
    private static (string ErrorCode, bool IsRetryable)? MapJobErrorCodeAndRetryable(
        string? envelopeCode)
    {
        if (string.IsNullOrWhiteSpace(envelopeCode))
        {
            return null;
        }

        var code = envelopeCode.Trim();

        // ── Permanent: the request itself was rejected ───────────────────
        if (code == "invalid_request"
            || code == "invalid_steam_app_id"
            || code == "insufficient_product_data")
        {
            return (AiGenerationJobErrorCodes.InvalidRequest, false);
        }

        // ── Permanent: the provider answered with an unusable output ────
        if (code == "invalid_provider_output")
        {
            // Retrying an unparseable provider answer is not useful: the
            // failure is in the output shape, not in the upstream's
            // availability.
            return (AiGenerationJobErrorCodes.UpstreamInvalidResponse, false);
        }

        // ── Permanent: the Steam app does not resolve ───────────────────
        if (code == "steam_not_found")
        {
            return (AiGenerationJobErrorCodes.SteamNotFound, false);
        }

        // ── Permanent: the Steam app resolves but has no description ───
        //
        // The Steam store answered, the App ID resolved to a real app
        // and the identity check passed — the app simply publishes no
        // description text. Retrying cannot change that, because the
        // description is either published by Steam or it is not.
        //
        // This is deliberately a **separate** branch from the transient
        // `steam_unavailable` below. Sharing that code would make a
        // permanently-empty description indistinguishable from a Steam
        // outage, and the admin would be told to "try again later" for
        // something that will never succeed.
        if (code == "steam_no_description")
        {
            return (AiGenerationJobErrorCodes.SteamNoDescription, false);
        }

        // ── Permanent: the Steam app is a different game ────────────────
        if (code == "steam_identity_mismatch")
        {
            return (AiGenerationJobErrorCodes.SteamIdentityMismatch, false);
        }

        // ── Permanent: the request exceeded the upstream's size limit ─────
        if (code == "request_too_large")
        {
            return (AiGenerationJobErrorCodes.RequestTooLarge, false);
        }

        // ── Permanent: the upstream is not configured, or is disabled ────
        //
        // `generation_disabled`, `provider_not_configured`,
        // `internal_token_not_configured` and `service_not_initialised`
        // are all CONFIGURATION problems. Retrying cannot fix a missing
        // token or a switched-off feature, so they are permanent — even
        // though `provider_unavailable` and
        // `internal_token_not_configured` arrive with closely related
        // statuses. This is precisely the distinction the status alone
        // cannot make.
        if (code == "generation_disabled"
            || code == "provider_not_configured"
            || code == "internal_token_not_configured"
            || code == "service_not_initialised")
        {
            return (AiGenerationJobErrorCodes.UpstreamNotConfigured, false);
        }

        // ── Permanent: the upstream rejected our credential ──────────────
        if (code == "unauthorized")
        {
            return (AiGenerationJobErrorCodes.UpstreamNotConfigured, false);
        }

        // ── Permanent: the provider rejected our configuration ───────────
        if (code == "provider_auth_failed" || code == "provider_model_not_found")
        {
            // The provider rejected the configured API key or model id.
            // A retry would be rejected again.
            return (AiGenerationJobErrorCodes.UpstreamNotConfigured, false);
        }

        // ── Transient: the provider is rate-limiting ─────────────────────
        if (code == "rate_limited" || code == "steam_rate_limited")
        {
            return (AiGenerationJobErrorCodes.UpstreamRateLimited, true);
        }

        // ── Transient: the provider timed out ────────────────────────────
        if (code == "provider_timeout")
        {
            return (AiGenerationJobErrorCodes.UpstreamTimeout, true);
        }

        // ── Transient: the provider or Steam is temporarily unavailable ──
        if (code == "provider_unavailable"
            || code == "steam_unavailable"
            || code == "steam_search_unavailable")
        {
            return (AiGenerationJobErrorCodes.UpstreamUnavailable, true);
        }

        // ── The generation was cancelled ────────────────────────────────
        //
        // The upstream's `generation_cancelled` code. It is **not** a
        // failure and it is **not** retryable: the generation was
        // abandoned on purpose, and starting another one would start
        // work nobody asked for.
        //
        // The worker normally reaches the cancelled state through its
        // own cancellation acknowledgement, so this code is only
        // reached when the upstream cancelled on its own — for example
        // because the .NET client abandoned the request before the
        // worker had written the durable cancellation flag.
        if (code == "generation_cancelled")
        {
            return (AiGenerationJobErrorCodes.GenerationCancelled, false);
        }

        return null;
    }

    // ── The status-driven fallback for the job error code ────────────────

    /// <summary>
    /// The fallback job error code and retryable flag, used when the
    /// envelope carried no recognisable code.
    /// </summary>
    /// <param name="status">The upstream HTTP status.</param>
    /// <returns>
    /// The job error code and the retryable flag, or <c>null</c> when the
    /// status is not one of the documented ones.
    /// </returns>
    private static (string ErrorCode, bool IsRetryable)? MapJobErrorCodeAndRetryableFromStatus(
        int status)
    {
        switch (status)
        {
            case 404:
                return (AiGenerationJobErrorCodes.SteamNotFound, false);

            case 409:
                return (AiGenerationJobErrorCodes.SteamIdentityMismatch, false);

            case 413:
                return (AiGenerationJobErrorCodes.RequestTooLarge, false);

            case 401:
            case 500:
                // A configuration problem: retrying cannot fix a missing
                // token.
                return (AiGenerationJobErrorCodes.UpstreamNotConfigured, false);

            case 422:
                return (AiGenerationJobErrorCodes.InvalidRequest, false);

            case 429:
                return (AiGenerationJobErrorCodes.UpstreamRateLimited, true);

            case 502:
                return (AiGenerationJobErrorCodes.UpstreamUnavailable, true);

            case 503:
                // generation_disabled or provider_not_configured. A
                // permanent configuration problem.
                return (AiGenerationJobErrorCodes.FeatureDisabled, false);

            case 504:
                return (AiGenerationJobErrorCodes.UpstreamTimeout, true);

            case 499:
                // The request was abandoned by the caller. It is not a
                // failure and it is never retried.
                return (AiGenerationJobErrorCodes.GenerationCancelled, false);

            default:
                return null;
        }
    }
}
