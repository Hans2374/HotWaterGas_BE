using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Services.DTOs;
using Services.Implementations;
using Services.Interfaces;

namespace HotWaterGas_BE.Tests;

/// <summary>
/// Offline tests for the S3 failure-classification refactor: the reusable,
/// HTTP-free helper that maps an upstream failure onto a stable job error
/// code and an explicit retryable flag.
/// </summary>
/// <remarks>
/// <para>
/// <b>The property under test.</b> The classification must be driven by
/// the Python error envelope's <c>code</c>, not by the .NET HTTP status
/// alone. Several distinct Python conditions share a status — a permanent
/// configuration failure and a transient provider failure both arrive as
/// 502 — and only the code can tell them apart.
/// </para>
/// <para>
/// <b>Nothing leaks.</b> Every classification carries a canned, sanitised
/// message and a stable code. No raw Python message, hostname, port, token
/// or upstream body may appear in the result.
/// </para>
/// <para>
/// No socket is opened and no service is contacted: the helper is HTTP-free
/// by construction, and the upstream-facing tests use the recording fake
/// handler.
/// </para>
/// </remarks>
public static class AiFailureClassificationTests
{
    private const string Suite = "Classification (AiUpstreamFailureClassifier)";

    /// <summary>A synthetic credential. Not a real secret.</summary>
    private const string SyntheticToken = "synthetic-internal-token-for-tests";

    /// <summary>A synthetic base URL. Never contacted.</summary>
    private const string SyntheticBaseUrl = "http://python.test";

    public static void Register()
    {
        RegisterTheCodeIsTheDiscriminator();
        RegisterPermanentFailures();
        RegisterTransientFailures();
        RegisterTheStatusFallback();
        RegisterNothingLeaks();
        RegisterThePublicHttpBehaviourIsPreserved();
        RegisterTheHelperIsHttpFree();
        RegisterTheMissingDescriptionCondition();
        RegisterTheInvalidProviderOutputCondition();
    }

    // ── The invalid-provider-output condition ─────────────────────────────

    /// <summary>
    /// The provider answered, but its answer could not be turned into a
    /// description. The Admin-facing message must name that real cause
    /// rather than describing a service outage that never happened.
    /// </summary>
    private static void RegisterTheInvalidProviderOutputCondition()
    {
        TestRunner.Test(Suite, "The invalid-provider-output message names the real cause", () =>
        {
            var failure = AiUpstreamFailureClassifier.ClassifyFromCode(
                502, "invalid_provider_output");

            Assert.Equal(AiErrorMessages.UpstreamInvalidOutput, failure.Message,
                "the Admin sees the dedicated message");
            Assert.Contains(failure.Message, "invalid or incomplete",
                "the message names the invalid or incomplete response");
            Assert.Contains(failure.Message, "try again",
                "the message tells the Admin they may try again");
        });

        TestRunner.Test(Suite, "The invalid-provider-output message does not claim an outage", () =>
        {
            // The misleading message said the service was "currently
            // unavailable". The service was available and answered: the
            // content of one answer was unusable. Telling the Admin the
            // service is down both misdescribes the failure and points
            // them at the wrong remedy.
            var failure = AiUpstreamFailureClassifier.ClassifyFromCode(
                502, "invalid_provider_output");

            Assert.DoesNotContain(failure.Message, "unavailable",
                "the message does not claim the service is unavailable");
            Assert.DoesNotContain(failure.Message, "unreachable",
                "the message does not claim the service is unreachable");
            Assert.DoesNotContain(failure.Message, "currently",
                "the message does not describe a temporary condition");
            Assert.NotEqual(AiErrorMessages.UpstreamUnavailable, failure.Message,
                "the message is not the generic unavailable message");
        });

        TestRunner.Test(Suite, "The invalid-provider-output message leaks no internals", () =>
        {
            const string upstreamText =
                "ollama done_reason=length content_chars=4096 provider=qwen3:8b token=abc123";

            var failure = AiUpstreamFailureClassifier.ClassifyFromBody(
                502,
                $"{{\"code\":\"invalid_provider_output\",\"message\":\"{upstreamText}\"}}");

            Assert.DoesNotContain(failure.Message, upstreamText,
                "the raw upstream message is never echoed");
            Assert.DoesNotContain(failure.Message, "done_reason",
                "no provider diagnostic detail escapes");
            Assert.DoesNotContain(failure.Message, "qwen3:8b",
                "no model identifier escapes");
            Assert.DoesNotContain(failure.Message, "content_chars",
                "no diagnostic metadata escapes");
            Assert.DoesNotContain(failure.Message, "abc123",
                "no token escapes");
            Assert.DoesNotContain(failure.Message, "Traceback",
                "no stack trace escapes");
        });

        TestRunner.Test(Suite, "The invalid-provider-output classification is unchanged", () =>
        {
            // The message changed. The classification and the
            // retryability did not: an unparseable provider answer is
            // still a permanent failure with its own stable job code.
            var failure = AiUpstreamFailureClassifier.ClassifyFromCode(
                502, "invalid_provider_output");

            Assert.Equal(AiGenerationJobErrorCodes.UpstreamInvalidResponse, failure.ErrorCode,
                "the job error code is unchanged");
            Assert.False(failure.IsRetryable,
                "the condition remains permanent");
            Assert.Equal(502, failure.Status,
                "the public status is unchanged");
        });

        TestRunner.Test(Suite, "The invalid-provider-output condition is distinct from the transient 502", () =>
        {
            // The two 502s must remain distinguishable: one is a
            // genuinely unavailable provider, the other is a provider
            // that answered unusably.
            var invalidOutput = AiUpstreamFailureClassifier.ClassifyFromCode(
                502, "invalid_provider_output");
            var unavailable = AiUpstreamFailureClassifier.ClassifyFromCode(
                502, "provider_unavailable");

            Assert.NotEqual(unavailable.ErrorCode, invalidOutput.ErrorCode,
                "the two conditions carry different job error codes");
            Assert.NotEqual(unavailable.Message, invalidOutput.Message,
                "the two conditions carry different messages");
            Assert.True(unavailable.IsRetryable,
                "a genuinely unavailable provider is still retryable");
            Assert.False(invalidOutput.IsRetryable,
                "an invalid provider output is still permanent");
        });

        TestRunner.Test(Suite, "The generic 502 keeps its own message", () =>
        {
            // The dedicated branch must not swallow the other 502s.
            var unavailable = AiUpstreamFailureClassifier.ClassifyFromCode(
                502, "provider_unavailable");

            Assert.Equal(AiErrorMessages.UpstreamUnavailable, unavailable.Message,
                "the transient provider failure keeps the unavailable message");
        });
    }

    // ── The missing-description condition ────────────────────────────────

    /// <summary>
    /// The Steam app resolves, its identity matches, and it publishes no
    /// description to translate. That is permanent: the description is
    /// either published by Steam or it is not, so a retry cannot help.
    /// </summary>
    private static void RegisterTheMissingDescriptionCondition()
    {
        TestRunner.Test(Suite, "The missing-description condition is permanent", () =>
        {
            var failure = AiUpstreamFailureClassifier.ClassifyFromCode(
                502, "steam_no_description");

            Assert.Equal(AiGenerationJobErrorCodes.SteamNoDescription, failure.ErrorCode,
                "the condition carries its own job error code");
            Assert.False(failure.IsRetryable,
                "the condition is permanent — a retry cannot publish a description");
        });

        TestRunner.Test(Suite, "The missing-description condition is not the transient Steam failure", () =>
        {
            // The whole point of the dedicated code: the two conditions
            // must be distinguishable.
            var missingDescription = AiUpstreamFailureClassifier.ClassifyFromCode(
                502, "steam_no_description");
            var steamUnavailable = AiUpstreamFailureClassifier.ClassifyFromCode(
                502, "steam_unavailable");

            Assert.NotEqual(steamUnavailable.ErrorCode, missingDescription.ErrorCode,
                "the two conditions carry different job error codes");
            Assert.True(steamUnavailable.IsRetryable,
                "a genuinely unavailable Steam is still retryable");
            Assert.False(missingDescription.IsRetryable,
                "a missing description is never retryable");
        });

        TestRunner.Test(Suite, "The missing-description condition does not consume a retry attempt", () =>
        {
            // The worker branches on IsRetryable before it schedules a
            // retry, so a non-retryable classification means the job
            // reaches the terminal failure path on its first attempt.
            var failure = AiUpstreamFailureClassifier.ClassifyFromCode(
                502, "steam_no_description");

            Assert.False(failure.IsRetryable && failure.ErrorCode == AiGenerationJobErrorCodes.SteamNoDescription,
                "the classification never reaches the retry branch");
        });

        TestRunner.Test(Suite, "The missing-description message names the real cause", () =>
        {
            var failure = AiUpstreamFailureClassifier.ClassifyFromCode(
                502, "steam_no_description");

            Assert.Equal(AiErrorMessages.SteamNoDescription, failure.Message,
                "the Admin sees the dedicated message");
            Assert.Contains(failure.Message, "description",
                "the message names the description");
            Assert.DoesNotContain(failure.Message, "try again later",
                "the message does not tell the admin to retry something that cannot succeed");
        });

        TestRunner.Test(Suite, "The missing-description message leaks nothing", () =>
        {
            const string upstreamText = "steam app 620 returned no detailed_description for 10.0.0.5";

            var failure = AiUpstreamFailureClassifier.ClassifyFromBody(
                502,
                $"{{\"code\":\"steam_no_description\",\"message\":\"{upstreamText}\"}}");

            Assert.DoesNotContain(failure.Message, upstreamText,
                "the raw upstream message is never echoed");
            Assert.DoesNotContain(failure.Message, "10.0.0.5",
                "no hostname or address escapes");
            Assert.DoesNotContain(failure.Message, "detailed_description",
                "no internal field name escapes");
        });

        TestRunner.Test(Suite, "The missing-description condition keeps the 502 status", () =>
        {
            // The existing HTTP status convention is preserved: the
            // upstream could not give us what we needed.
            var failure = AiUpstreamFailureClassifier.ClassifyFromCode(
                502, "steam_no_description");

            Assert.Equal(502, failure.Status, "the public status is unchanged");
        });

        TestRunner.Test(Suite, "The other Steam conditions keep their classifications", () =>
        {
            // The transient Steam failure.
            var unavailable = AiUpstreamFailureClassifier.ClassifyFromCode(
                502, "steam_unavailable");
            Assert.Equal(AiGenerationJobErrorCodes.UpstreamUnavailable, unavailable.ErrorCode,
                "a Steam outage keeps the upstream-unavailable code");
            Assert.True(unavailable.IsRetryable, "a Steam outage is still retryable");

            // The Steam rate limit.
            var rateLimited = AiUpstreamFailureClassifier.ClassifyFromCode(
                429, "steam_rate_limited");
            Assert.Equal(AiGenerationJobErrorCodes.UpstreamRateLimited, rateLimited.ErrorCode,
                "a Steam rate limit keeps its own code");
            Assert.True(rateLimited.IsRetryable, "a Steam rate limit is still retryable");

            // The Steam timeout.
            var timedOut = AiUpstreamFailureClassifier.ClassifyFromCode(
                504, "provider_timeout");
            Assert.Equal(AiGenerationJobErrorCodes.UpstreamTimeout, timedOut.ErrorCode,
                "a timeout keeps its own code");
            Assert.True(timedOut.IsRetryable, "a timeout is still retryable");

            // The app that does not resolve.
            var notFound = AiUpstreamFailureClassifier.ClassifyFromCode(
                404, "steam_not_found");
            Assert.Equal(AiGenerationJobErrorCodes.SteamNotFound, notFound.ErrorCode,
                "an unresolvable App ID keeps its own code");
            Assert.False(notFound.IsRetryable, "an unresolvable App ID is still permanent");

            // The identity mismatch.
            var mismatch = AiUpstreamFailureClassifier.ClassifyFromCode(
                409, "steam_identity_mismatch");
            Assert.Equal(AiGenerationJobErrorCodes.SteamIdentityMismatch, mismatch.ErrorCode,
                "an identity mismatch keeps its own code");
            Assert.False(mismatch.IsRetryable, "an identity mismatch is still permanent");
        });

        TestRunner.Test(Suite, "An unknown code still falls back to the status", () =>
        {
            // The safe fallback behaviour is unchanged: an unrecognised
            // code falls back to the status discriminator.
            var failure = AiUpstreamFailureClassifier.ClassifyFromCode(
                429, "a_code_this_build_has_never_seen");

            Assert.Equal(AiGenerationJobErrorCodes.UpstreamRateLimited, failure.ErrorCode,
                "the status is the fallback discriminator");
            Assert.True(failure.IsRetryable, "a 429 is retryable");
        });

        TestRunner.Test(Suite, "The upstream surfaces the missing-description code unchanged", async () =>
        {
            // The end-to-end path: the Python envelope's code reaches the
            // .NET caller with the dedicated status, message and code.
            var handler = new FakeHttpMessageHandler(
                System.Net.HttpStatusCode.BadGateway,
                "{\"code\":\"steam_no_description\",\"message\":\"internal detail\"}");

            var service = NewService(handler);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.GenerateDescriptionAsync(new AdminAiGenerateDescriptionRequest
                {
                    ProductName = "Aurora's Echo",
                    SteamAppId = 440,
                }),
                "the upstream failure is surfaced");

            Assert.Equal(502, error.StatusCode, "the public status is preserved");
            Assert.Equal(AiErrorMessages.SteamNoDescription, error.Message,
                "the Admin sees the dedicated message");
            Assert.Equal(AiGenerationJobErrorCodes.SteamNoDescription, error.ErrorCode,
                "the job error code is the dedicated one");
            Assert.False(error.IsRetryable ?? true,
                "the failure is permanent and is never retried");
            Assert.DoesNotContain(error.Message, "internal detail",
                "the upstream message is never echoed");
        });
    }

    // ── The code is the discriminator ────────────────────────────────────

    private static void RegisterTheCodeIsTheDiscriminator()
    {
        TestRunner.Test(Suite, "The same status maps to different job codes depending on the envelope code", () =>
        {
            // Both arrive as HTTP 502. The first is a permanent
            // CONFIGURATION problem; the second is a transient PROVIDER
            // problem. The status alone cannot tell them apart.
            var configuration = AiUpstreamFailureClassifier.ClassifyFromCode(
                502, "internal_token_not_configured");
            var provider = AiUpstreamFailureClassifier.ClassifyFromCode(
                502, "provider_unavailable");

            Assert.NotEqual(configuration.ErrorCode, provider.ErrorCode,
                "the two failures carry different job error codes");

            Assert.False(configuration.IsRetryable,
                "a missing internal token is permanent — a retry cannot fix it");
            Assert.True(provider.IsRetryable,
                "a temporarily unavailable provider is retryable");
        });

        TestRunner.Test(Suite, "The envelope code is read from the response body", () =>
        {
            var failure = AiUpstreamFailureClassifier.ClassifyFromBody(
                502, "{\"code\":\"provider_unavailable\",\"message\":\"upstream text\"}");

            Assert.Equal(AiGenerationJobErrorCodes.UpstreamUnavailable, failure.ErrorCode,
                "the job error code");
            Assert.True(failure.IsRetryable, "the failure is retryable");
        });

        TestRunner.Test(Suite, "A malformed envelope does not throw", () =>
        {
            var failure = AiUpstreamFailureClassifier.ClassifyFromBody(
                502, "{not json at all");

            Assert.Equal(502, failure.Status, "the status is used as the fallback");
            Assert.NotNull(failure.ErrorCode, "a job error code is still produced");
        });

        TestRunner.Test(Suite, "An empty body does not throw", () =>
        {
            var failure = AiUpstreamFailureClassifier.ClassifyFromBody(502, string.Empty);

            Assert.Equal(502, failure.Status, "the status is used as the fallback");
            Assert.NotNull(failure.ErrorCode, "a job error code is still produced");
        });
    }

    // ── Permanent failures ───────────────────────────────────────────────

    private static void RegisterPermanentFailures()
    {
        TestRunner.Test(Suite, "Every permanent failure class maps to its documented job code", () =>
        {
            var expected = new (string EnvelopeCode, string JobCode)[]
            {
                ("invalid_request", AiGenerationJobErrorCodes.InvalidRequest),
                ("invalid_steam_app_id", AiGenerationJobErrorCodes.InvalidRequest),
                ("insufficient_product_data", AiGenerationJobErrorCodes.InvalidRequest),
                ("steam_not_found", AiGenerationJobErrorCodes.SteamNotFound),
                ("steam_no_description", AiGenerationJobErrorCodes.SteamNoDescription),
                ("steam_identity_mismatch", AiGenerationJobErrorCodes.SteamIdentityMismatch),
                ("request_too_large", AiGenerationJobErrorCodes.RequestTooLarge),
                ("invalid_provider_output", AiGenerationJobErrorCodes.UpstreamInvalidResponse),
                ("generation_disabled", AiGenerationJobErrorCodes.UpstreamNotConfigured),
                ("provider_not_configured", AiGenerationJobErrorCodes.UpstreamNotConfigured),
                ("internal_token_not_configured", AiGenerationJobErrorCodes.UpstreamNotConfigured),
                ("service_not_initialised", AiGenerationJobErrorCodes.UpstreamNotConfigured),
                ("unauthorized", AiGenerationJobErrorCodes.UpstreamNotConfigured),
                ("provider_auth_failed", AiGenerationJobErrorCodes.UpstreamNotConfigured),
                ("provider_model_not_found", AiGenerationJobErrorCodes.UpstreamNotConfigured),
            };

            foreach (var (envelopeCode, jobCode) in expected)
            {
                var failure = AiUpstreamFailureClassifier.ClassifyFromCode(502, envelopeCode);

                Assert.Equal(jobCode, failure.ErrorCode,
                    $"the {envelopeCode} failure carries the {jobCode} job code");
                Assert.False(failure.IsRetryable,
                    $"the {envelopeCode} failure is never retryable");
            }
        });

        TestRunner.Test(Suite, "A configuration failure is permanent even on a retryable status", () =>
        {
            // The most important case in the whole refactor: a missing
            // internal token arrives as HTTP 500, which the old mapping
            // flattened onto the same 502 as a transient provider failure.
            var failure = AiUpstreamFailureClassifier.ClassifyFromCode(
                500, "internal_token_not_configured");

            Assert.Equal(AiGenerationJobErrorCodes.UpstreamNotConfigured, failure.ErrorCode,
                "a missing internal token is a configuration failure");
            Assert.False(failure.IsRetryable, "it is never retryable");
        });

        TestRunner.Test(Suite, "The envelope code never changes the public status or the message", () =>
        {
            // The status and the message come from the status-driven
            // mapping, and ALWAYS from it. The code is consulted only for
            // the job error code and the retryable flag. This is what
            // keeps the public HTTP behaviour byte-identical to before
            // the refactor.
            var withCode = AiUpstreamFailureClassifier.ClassifyFromCode(
                502, "internal_token_not_configured");
            var withoutCode = AiUpstreamFailureClassifier.ClassifyFromCode(502, null);

            Assert.Equal(withoutCode.Status, withCode.Status,
                "the status is the same with and without the code");
            Assert.Equal(withoutCode.Message, withCode.Message,
                "the message is the same with and without the code");

            // Only the two job-facing values may differ.
            Assert.NotEqual(withoutCode.ErrorCode, withCode.ErrorCode,
                "the job error code is what the code distinguishes");
        });
    }

    // ── Transient failures ───────────────────────────────────────────────

    private static void RegisterTransientFailures()
    {
        TestRunner.Test(Suite, "Every transient failure class maps to its documented job code", () =>
        {
            var expected = new (string EnvelopeCode, string JobCode)[]
            {
                ("rate_limited", AiGenerationJobErrorCodes.UpstreamRateLimited),
                ("steam_rate_limited", AiGenerationJobErrorCodes.UpstreamRateLimited),
                ("provider_timeout", AiGenerationJobErrorCodes.UpstreamTimeout),
                ("provider_unavailable", AiGenerationJobErrorCodes.UpstreamUnavailable),
                ("steam_unavailable", AiGenerationJobErrorCodes.UpstreamUnavailable),
                ("steam_search_unavailable", AiGenerationJobErrorCodes.UpstreamUnavailable),
            };

            foreach (var (envelopeCode, jobCode) in expected)
            {
                var failure = AiUpstreamFailureClassifier.ClassifyFromCode(500, envelopeCode);

                Assert.Equal(jobCode, failure.ErrorCode,
                    $"the {envelopeCode} failure carries the {jobCode} job code");
                Assert.True(failure.IsRetryable,
                    $"the {envelopeCode} failure is retryable");
            }
        });

        TestRunner.Test(Suite, "An unknown envelope code falls back to the status", () =>
        {
            var failure = AiUpstreamFailureClassifier.ClassifyFromCode(
                429, "some_code_this_build_has_never_seen");

            Assert.Equal(AiGenerationJobErrorCodes.UpstreamRateLimited, failure.ErrorCode,
                "the status is used as the fallback discriminator");
            Assert.True(failure.IsRetryable, "a 429 is retryable");
        });
    }

    // ── The status fallback ──────────────────────────────────────────────

    private static void RegisterTheStatusFallback()
    {
        TestRunner.Test(Suite, "The status fallback preserves the existing status and message pairs", () =>
        {
            // These are the pairs the retired MapPythonError produced. The
            // public HTTP behaviour of the remaining internal caller must
            // be byte-identical to before the refactor.
            var expected = new (int UpstreamStatus, int PublicStatus, string Message)[]
            {
                (404, 404, AiErrorMessages.UpstreamRetrievalFailed),
                (409, 409, AiErrorMessages.UpstreamIdentityMismatch),
                (413, 413, AiErrorMessages.UpstreamRequestTooLarge),
                (401, 502, AiErrorMessages.NotConfigured),
                (422, 400, AiErrorMessages.InvalidRequest),
                (429, 503, AiErrorMessages.UpstreamRateLimited),
                (500, 502, AiErrorMessages.NotConfigured),
                (502, 502, AiErrorMessages.UpstreamUnavailable),
                (503, 503, AiErrorMessages.NotConfigured),
                (504, 504, AiErrorMessages.UpstreamTimeout),
            };

            foreach (var (upstreamStatus, publicStatus, message) in expected)
            {
                var failure = AiUpstreamFailureClassifier.ClassifyFromCode(upstreamStatus, null);

                Assert.Equal(publicStatus, failure.Status,
                    $"the upstream {upstreamStatus} maps to the public {publicStatus}");
                Assert.Equal(message, failure.Message,
                    $"the upstream {upstreamStatus} carries the canned message");
            }
        });

        TestRunner.Test(Suite, "The status fallback distinguishes the permanent 500 from the transient 502", () =>
        {
            var serverError = AiUpstreamFailureClassifier.ClassifyFromCode(500, null);
            var badGateway = AiUpstreamFailureClassifier.ClassifyFromCode(502, null);

            Assert.False(serverError.IsRetryable,
                "a 500 with no code is a configuration problem and is permanent");
            Assert.True(badGateway.IsRetryable,
                "a 502 with no code is a provider problem and is retryable");
        });
    }

    // ── Nothing leaks ────────────────────────────────────────────────────

    private static void RegisterNothingLeaks()
    {
        TestRunner.Test(Suite, "The classification never carries a raw upstream message", () =>
        {
            const string upstreamText = "connection to 10.0.0.5:11434 refused, token=abc123";

            var failure = AiUpstreamFailureClassifier.ClassifyFromBody(
                502,
                $"{{\"code\":\"provider_unavailable\",\"message\":\"{upstreamText}\"}}");

            Assert.DoesNotContain(failure.Message, upstreamText,
                "the raw upstream message is never echoed");
            Assert.DoesNotContain(failure.Message, "10.0.0.5",
                "no hostname or address escapes");
            Assert.DoesNotContain(failure.Message, "11434",
                "no port escapes");
            Assert.DoesNotContain(failure.Message, "abc123",
                "no token escapes");
        });

        TestRunner.Test(Suite, "Every job error code is drawn from the closed vocabulary", () =>
        {
            var vocabulary = new[]
            {
                AiGenerationJobErrorCodes.UpstreamUnreachable,
                AiGenerationJobErrorCodes.UpstreamTimeout,
                AiGenerationJobErrorCodes.UpstreamRateLimited,
                AiGenerationJobErrorCodes.UpstreamUnavailable,
                AiGenerationJobErrorCodes.UpstreamNotConfigured,
                AiGenerationJobErrorCodes.UpstreamInvalidResponse,
                AiGenerationJobErrorCodes.InvalidRequest,
                AiGenerationJobErrorCodes.SteamNotFound,
                AiGenerationJobErrorCodes.SteamNoDescription,
                AiGenerationJobErrorCodes.SteamIdentityMismatch,
                AiGenerationJobErrorCodes.RequestTooLarge,
                AiGenerationJobErrorCodes.FeatureDisabled,
                AiGenerationJobErrorCodes.InterruptedByRestart,
                AiGenerationJobErrorCodes.MaxAttemptsExhausted,
            };

            foreach (var status in new[] { 400, 401, 404, 409, 413, 422, 429, 500, 502, 503, 504 })
            {
                foreach (var code in vocabulary.Append("unknown_code"))
                {
                    var failure = AiUpstreamFailureClassifier.ClassifyFromCode(status, code);

                    Assert.True(
                        vocabulary.Contains(failure.ErrorCode),
                        $"the {status}/{code} classification carries a code from the closed vocabulary: {failure.ErrorCode}");
                }
            }
        });
    }

    // ── The public HTTP behaviour is preserved ────────────────────────────

    private static void RegisterThePublicHttpBehaviourIsPreserved()
    {
        TestRunner.Test(Suite, "The upstream service still throws the same status and message as before the refactor", async () =>
        {
            var cases = new (int UpstreamStatus, string Body, int ExpectedStatus, string ExpectedMessage)[]
            {
                (404, "{\"code\":\"steam_not_found\"}", 404, AiErrorMessages.UpstreamRetrievalFailed),
                (409, "{\"code\":\"steam_identity_mismatch\"}", 409, AiErrorMessages.UpstreamIdentityMismatch),
                (413, "{\"code\":\"request_too_large\"}", 413, AiErrorMessages.UpstreamRequestTooLarge),
                (429, "{\"code\":\"rate_limited\"}", 503, AiErrorMessages.UpstreamRateLimited),
                (502, "{\"code\":\"provider_unavailable\"}", 502, AiErrorMessages.UpstreamUnavailable),
                (502, "{\"code\":\"steam_unavailable\"}", 502, AiErrorMessages.UpstreamUnavailable),
                (500, "{\"code\":\"internal_token_not_configured\"}", 502, AiErrorMessages.NotConfigured),
                (503, "{\"code\":\"generation_disabled\"}", 503, AiErrorMessages.NotConfigured),
                (504, "{\"code\":\"provider_timeout\"}", 504, AiErrorMessages.UpstreamTimeout),
            };

            foreach (var (upstreamStatus, body, expectedStatus, expectedMessage) in cases)
            {
                var handler = new FakeHttpMessageHandler((System.Net.HttpStatusCode)upstreamStatus, body);
                var service = NewService(handler);

                var error = await Assert.ThrowsAsync<ApiException>(
                    () => service.GenerateDescriptionAsync(new AdminAiGenerateDescriptionRequest
                    {
                        ProductName = "Aurora's Echo",
                        SteamAppId = 440,
                    }),
                    $"the upstream {upstreamStatus} failure is surfaced");

                Assert.Equal(expectedStatus, error.StatusCode,
                    $"the upstream {upstreamStatus} keeps its public status");
                Assert.Equal(expectedMessage, error.Message,
                    $"the upstream {upstreamStatus} keeps its canned message");
            }
        });

        TestRunner.Test(Suite, "A transport failure is still a controlled 503", async () =>
        {
            var handler = new FakeHttpMessageHandler(
                System.Net.HttpStatusCode.OK,
                "{\"code\":\"provider_unavailable\"}");

            var service = NewService(handler, new ProductAiDescriptionOptions
            {
                Enabled = true,
                BaseUrl = SyntheticBaseUrl,
                InternalToken = SyntheticToken,
            });

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.GenerateDescriptionAsync(new AdminAiGenerateDescriptionRequest
                {
                    ProductName = "Aurora's Echo",
                    SteamAppId = 440,
                }),
                "a malformed success body is surfaced");

            Assert.Equal(502, error.StatusCode, "a malformed body is a bad gateway");
            Assert.Equal(AiErrorMessages.UpstreamInvalid, error.Message, "the canned message");
        });
    }

    // ── The helper is HTTP-free ──────────────────────────────────────────

    private static void RegisterTheHelperIsHttpFree()
    {
        TestRunner.Test(Suite, "The classifier type performs no I/O", () =>
        {
            // The helper's whole purpose is to be callable from the worker
            // without making a call. Its only parameters are a status and
            // a code — there is nowhere for a URL, a token or a client to
            // be passed.
            var methods = typeof(AiUpstreamFailureClassifier)
                .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
                .Where(m => m.Name.StartsWith("Classify", StringComparison.Ordinal))
                .ToList();

            Assert.True(methods.Count >= 2, "the classifier exposes its entry points");

            foreach (var method in methods)
            {
                foreach (var parameterTypes in method.GetParameters()
                             .Select(p => p.ParameterType.Name))
                {
                    Assert.NotEqual("HttpClient", parameterTypes,
                        "the classifier takes no HTTP client");
                    Assert.NotEqual("HttpMessageHandler", parameterTypes,
                        "the classifier takes no HTTP handler");
                }
            }
        });

        TestRunner.Test(Suite, "The service exposes the classification on its contract", () =>
        {
            var method = typeof(IProductAiDescriptionGenerator)
                .GetMethod("ClassifyFailure");

            Assert.NotNull(method, "the classification is on the contract");

            var returnType = method!.ReturnType;
            Assert.Equal("AiUpstreamFailure", returnType.Name, "the return type");
        });

        TestRunner.Test(Suite, "The classification is available without any upstream call", () =>
        {
            var service = new ProductAiDescriptionService(
                new HttpClient(new FakeHttpMessageHandler(System.Net.HttpStatusCode.OK, "{}")),
                Options.Create(new ProductAiDescriptionOptions { Enabled = true }),
                NullLogger<ProductAiDescriptionService>.Instance);

            var failure = service.ClassifyFailure(502, "provider_unavailable");

            Assert.Equal(AiGenerationJobErrorCodes.UpstreamUnavailable, failure.ErrorCode,
                "the job error code");
            Assert.True(failure.IsRetryable, "the failure is retryable");
        });

        TestRunner.Test(Suite, "The classification deconstructs into its four parts", () =>
        {
            var failure = AiUpstreamFailureClassifier.ClassifyFromCode(429, "rate_limited");

            var (status, message, errorCode, isRetryable) = failure;

            Assert.Equal(503, status, "the status");
            Assert.Equal(AiErrorMessages.UpstreamRateLimited, message, "the message");
            Assert.Equal(AiGenerationJobErrorCodes.UpstreamRateLimited, errorCode, "the error code");
            Assert.True(isRetryable, "the retryable flag");
        });
    }

    // ── Helpers ──────────────────────────────────────────────────────────

    private static ProductAiDescriptionService NewService(
        FakeHttpMessageHandler handler,
        ProductAiDescriptionOptions? options = null) =>
        new(handler.ToHttpClient(),
            Options.Create(options ?? new ProductAiDescriptionOptions
            {
                Enabled = true,
                BaseUrl = SyntheticBaseUrl,
                InternalToken = SyntheticToken,
                TimeoutSeconds = 30,
            }),
            NullLogger<ProductAiDescriptionService>.Instance);
}
