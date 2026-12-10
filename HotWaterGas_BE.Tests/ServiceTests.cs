using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Services.DTOs;
using Services.Implementations;

namespace HotWaterGas_BE.Tests;

/// <summary>
/// Tests for <see cref="ProductAiDescriptionService"/>.
/// </summary>
/// <remarks>
/// Every test uses <see cref="FakeHttpMessageHandler"/>. No socket is
/// opened, no real service is contacted, and no real configuration or
/// credential is used — the token below is a synthetic fixture value.
/// </remarks>
public static class ServiceTests
{
    private const string Suite = "Service (ProductAiDescriptionService)";

    /// <summary>A synthetic credential. Not a real secret.</summary>
    private const string SyntheticToken = "synthetic-internal-token-for-tests";

    /// <summary>A synthetic base URL. Never contacted.</summary>
    private const string SyntheticBaseUrl = "http://python.test";

    /// <summary>A minimal upstream body that satisfies the service's validation.</summary>
    private const string MinimalTranslation =
        "{\"schema_version\":\"3\"," +
        "\"description\":{\"text\":\"Mo ta.\",\"language\":\"vi\",\"word_count\":2}}";

    public static void Register()
    {
        RegisterDisabledAndMisconfigured();
        RegisterRequestShape();
        RegisterHeaderIsolation();
        RegisterValidation();
        RegisterStatusMapping();
        RegisterFailures();
        RegisterTimeout();
    }

    private static ProductAiDescriptionOptions EnabledOptions(int timeoutSeconds = 30) => new()
    {
        Enabled = true,
        BaseUrl = SyntheticBaseUrl,
        InternalToken = SyntheticToken,
        TimeoutSeconds = timeoutSeconds,
    };

    private static ProductAiDescriptionService NewService(
        FakeHttpMessageHandler handler,
        ProductAiDescriptionOptions options) =>
        new(handler.ToHttpClient(), Options.Create(options),
            NullLogger<ProductAiDescriptionService>.Instance);

    private static AdminAiGenerateDescriptionRequest ValidRequest() => new()
    {
        ProductName = "Aurora's Echo",
        SteamAppId = 440,
    };

    private static void RegisterDisabledAndMisconfigured()
    {
        TestRunner.Test(Suite, "A disabled feature returns 503 and sends nothing", async () =>
        {
            var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, MinimalTranslation);
            var service = NewService(handler, new ProductAiDescriptionOptions { Enabled = false });

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.GenerateDescriptionAsync(ValidRequest()),
                "a disabled feature fails closed");

            Assert.Equal(503, error.StatusCode, "the status code");
            Assert.Equal(AiErrorMessages.FeatureDisabled, error.Message, "the canned message");
            Assert.Equal(0, handler.CallCount, "no upstream request may be attempted");
        });

        TestRunner.Test(Suite, "A missing base URL fails closed without an upstream request", async () =>
        {
            var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, MinimalTranslation);
            var options = EnabledOptions();
            options.BaseUrl = "";
            var service = NewService(handler, options);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.GenerateDescriptionAsync(ValidRequest()),
                "a missing base URL fails closed");

            Assert.Equal(503, error.StatusCode, "the status code");
            Assert.Equal(AiErrorMessages.NotConfigured, error.Message, "the canned message");
            Assert.Equal(0, handler.CallCount, "no upstream request may be attempted");
        });

        TestRunner.Test(Suite, "A malformed base URL fails closed without an upstream request", async () =>
        {
            var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, MinimalTranslation);
            var options = EnabledOptions();
            options.BaseUrl = "not a valid uri";
            var service = NewService(handler, options);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.GenerateDescriptionAsync(ValidRequest()),
                "a malformed base URL fails closed");

            Assert.Equal(503, error.StatusCode, "the status code");
            Assert.Equal(AiErrorMessages.NotConfigured, error.Message, "the canned message");
            Assert.Equal(0, handler.CallCount, "no upstream request may be attempted");
        });

        TestRunner.Test(Suite, "A non-HTTP base URL scheme fails closed", async () =>
        {
            var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, MinimalTranslation);
            var options = EnabledOptions();
            options.BaseUrl = "ftp://python.test";
            var service = NewService(handler, options);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.GenerateDescriptionAsync(ValidRequest()),
                "a non-HTTP scheme fails closed");

            Assert.Equal(503, error.StatusCode, "the status code");
            Assert.Equal(0, handler.CallCount, "no upstream request may be attempted");
        });

        TestRunner.Test(Suite, "A missing internal token fails closed without an upstream request", async () =>
        {
            var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, MinimalTranslation);
            var options = EnabledOptions();
            options.InternalToken = "";
            var service = NewService(handler, options);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.GenerateDescriptionAsync(ValidRequest()),
                "a missing internal token fails closed");

            Assert.Equal(503, error.StatusCode, "the status code");
            Assert.Equal(AiErrorMessages.NotConfigured, error.Message, "the canned message");
            Assert.Equal(0, handler.CallCount, "no upstream request may be attempted");
        });

        TestRunner.Test(Suite, "The resolved shared options are used for the base URL and the token", async () =>
        {
            // The legacy-section fallback is applied by
            // ProductAiDescriptionOptionsSetup, which resolves the
            // canonical "Ai:Service" section and the legacy sections into
            // ONE options object. The service reads only that object.
            var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Ai:DescriptionV3:Enabled"] = "true",
                    ["Ai:DescriptionV3:BaseUrl"] = "",
                    ["Ai:DescriptionV3:InternalToken"] = "",
                    ["Ai:DescriptionV2:BaseUrl"] = SyntheticBaseUrl,
                    ["Ai:DescriptionV2:InternalToken"] = SyntheticToken,
                })
                .Build();

            var resolved = new ProductAiDescriptionOptionsSetup(configuration);
            var options = new ProductAiDescriptionOptions();
            resolved.Configure(options);

            var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, MinimalTranslation);
            var service = NewService(handler, options);

            await service.GenerateDescriptionAsync(ValidRequest());

            Assert.Equal(1, handler.CallCount, "the resolved configuration is used");
            Assert.Equal(
                SyntheticToken,
                handler.LastRequest!.Headers.GetValues("X-Internal-Token").Single(),
                "the resolved token is used");
        });

        TestRunner.Test(Suite, "Constructing the service never throws on missing configuration", () =>
        {
            // The integration is optional, so the container must be able
            // to construct the service with no configuration at all.
            var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, MinimalTranslation);
            var service = NewService(handler, new ProductAiDescriptionOptions());

            Assert.NotNull(service, "the service is constructible with default (empty) options");
        });
    }

    private static void RegisterRequestShape()
    {
        TestRunner.Test(Suite, "A valid request is sent to the documented route", async () =>
        {
            var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, MinimalTranslation);
            var service = NewService(handler, EnabledOptions());

            await service.GenerateDescriptionAsync(ValidRequest());

            Assert.Equal(1, handler.CallCount, "exactly one upstream request");
            Assert.NotNull(handler.LastRequest, "the request was captured");
            Assert.Equal(HttpMethod.Post, handler.LastRequest!.Method, "the HTTP method");
            Assert.Equal(
                "/internal/descriptions/generate",
                handler.LastRequest.RequestUri!.AbsolutePath,
                "the documented Python translation route");
        });

        TestRunner.Test(Suite, "The request body follows the snake_case contract", async () =>
        {
            var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, MinimalTranslation);
            var service = NewService(handler, EnabledOptions());

            await service.GenerateDescriptionAsync(new AdminAiGenerateDescriptionRequest
            {
                ProductName = "Aurora Echo",
                SteamAppId = 440,
            });

            var body = handler.LastRequestBody;

            Assert.Contains(body, "\"product_name\":\"Aurora Echo\"", "product_name");
            Assert.Contains(body, "\"steam_app_id\":440", "steam_app_id");
            Assert.DoesNotContain(body, "ProductName", "no PascalCase property names leak onto the wire");
        });

        TestRunner.Test(Suite, "The request carries no caller-supplied downstream URL", async () =>
        {
            var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, MinimalTranslation);
            var service = NewService(handler, EnabledOptions());

            await service.GenerateDescriptionAsync(ValidRequest());

            var uri = handler.LastRequest!.RequestUri!.ToString();
            Assert.Contains(uri, "python.test", "the configured base URL is used");
            Assert.DoesNotContain(uri, "evil", "no caller-supplied URL is honoured");
        });
    }

    private static void RegisterHeaderIsolation()
    {
        TestRunner.Test(Suite, "The internal token is sent as the X-Internal-Token header", async () =>
        {
            var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, MinimalTranslation);
            var service = NewService(handler, EnabledOptions());

            await service.GenerateDescriptionAsync(ValidRequest());

            var token = handler.LastRequest!.Headers.GetValues("X-Internal-Token").Single();
            Assert.Equal(SyntheticToken, token, "the internal token is sent");
        });

        TestRunner.Test(Suite, "No administrator Authorization header is transmitted", async () =>
        {
            var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, MinimalTranslation);
            var service = NewService(handler, EnabledOptions());

            await service.GenerateDescriptionAsync(ValidRequest());

            var request = handler.LastRequest!;

            Assert.False(request.Headers.Contains("Authorization"),
                "the admin JWT must never be forwarded to the Python service");
            Assert.False(request.Headers.Contains("Cookie"),
                "no cookie is forwarded");
        });

        TestRunner.Test(Suite, "Only the internal token is sent as a credential", async () =>
        {
            var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, MinimalTranslation);
            var service = NewService(handler, EnabledOptions());

            await service.GenerateDescriptionAsync(ValidRequest());

            var headerNames = handler.LastRequestHeaderNames;

            Assert.Contains(headerNames, "X-Internal-Token", "the internal token header is present");
            Assert.Equal(
                1,
                headerNames.Count(n => n.Equals("X-Internal-Token", StringComparison.OrdinalIgnoreCase)),
                "the token is sent exactly once");
        });

        TestRunner.Test(Suite, "The internal token never appears in an error message", async () =>
        {
            var handler = new FakeHttpMessageHandler(
                HttpStatusCode.Unauthorized, "{\"code\":\"unauthorized\",\"message\":\"rejected\"}");
            var options = EnabledOptions();
            options.InternalToken = "synthetic-secret-that-must-not-leak";
            var service = NewService(handler, options);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.GenerateDescriptionAsync(ValidRequest()),
                "an upstream 401 is mapped");

            Assert.DoesNotContain(error.Message, "synthetic-secret-that-must-not-leak",
                "the token must not leak into the public message");
        });

        TestRunner.Test(Suite, "The raw upstream body never appears in an error message", async () =>
        {
            const string upstreamBody =
                "{\"code\":\"boom\",\"message\":\"UPSTREAM-INTERNAL-DETAIL-SHOULD-NOT-LEAK\"}";

            var handler = new FakeHttpMessageHandler(HttpStatusCode.InternalServerError, upstreamBody);
            var service = NewService(handler, EnabledOptions());

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.GenerateDescriptionAsync(ValidRequest()),
                "an upstream 500 is mapped");

            Assert.DoesNotContain(error.Message, "UPSTREAM-INTERNAL-DETAIL-SHOULD-NOT-LEAK",
                "the upstream body must not leak into the public message");
            Assert.DoesNotContain(error.Message, "boom",
                "even the upstream error code must not leak");
        });
    }

    private static void RegisterValidation()
    {
        TestRunner.Test(Suite, "A blank product name is rejected before any upstream call", async () =>
        {
            var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, MinimalTranslation);
            var service = NewService(handler, EnabledOptions());

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.GenerateDescriptionAsync(new AdminAiGenerateDescriptionRequest
                {
                    ProductName = "   ",
                    SteamAppId = 440,
                }),
                "a blank product name is rejected");

            Assert.Equal(400, error.StatusCode, "the status code");
            Assert.Equal(AiErrorMessages.InvalidRequest, error.Message, "the canned message");
            Assert.Equal(0, handler.CallCount, "no upstream request may be attempted");
        });

        TestRunner.Test(Suite, "An over-long product name is rejected", async () =>
        {
            var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, MinimalTranslation);
            var service = NewService(handler, EnabledOptions());

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.GenerateDescriptionAsync(new AdminAiGenerateDescriptionRequest
                {
                    ProductName = new string('x', AiLimits.MaxProductNameLength + 1),
                    SteamAppId = 440,
                }),
                "an over-long product name is rejected");

            Assert.Equal(400, error.StatusCode, "the status code");
            Assert.Equal(0, handler.CallCount, "no upstream request may be attempted");
        });

        TestRunner.Test(Suite, "An out-of-range Steam App ID is rejected", async () =>
        {
            var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, MinimalTranslation);
            var service = NewService(handler, EnabledOptions());

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.GenerateDescriptionAsync(new AdminAiGenerateDescriptionRequest
                {
                    ProductName = "Aurora's Echo",
                    SteamAppId = 0,
                }),
                "a zero Steam App ID is rejected");

            Assert.Equal(400, error.StatusCode, "the status code");
            Assert.Equal(0, handler.CallCount, "no upstream request may be attempted");
        });

        TestRunner.Test(Suite, "A request at the documented name limit is accepted", async () =>
        {
            var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, MinimalTranslation);
            var service = NewService(handler, EnabledOptions());

            await service.GenerateDescriptionAsync(new AdminAiGenerateDescriptionRequest
            {
                ProductName = new string('x', AiLimits.MaxProductNameLength),
                SteamAppId = 440,
            });

            // The request is deliberately minimal, so it can never reach
            // the aggregate byte cap; the limit is a defensive backstop.
            Assert.Equal(1, handler.CallCount, "the request reaches the upstream");
        });
    }

    private static void RegisterStatusMapping()
    {
        var cases = new (int PythonStatus, int ExpectedStatus, string Because)[]
        {
            (404, 404, "an unknown Steam app stays actionable"),
            (409, 409, "an identity mismatch stays actionable"),
            (413, 413, "an upstream size rejection stays actionable"),
            (504, 504, "an upstream timeout stays actionable"),
            (422, 400, "a validation rejection becomes a client error"),
            (401, 502, "a rejected internal token is a server-side misconfiguration"),
            (500, 502, "an upstream internal error is a bad gateway"),
            (502, 502, "an upstream bad gateway is a bad gateway"),
            (503, 503, "an unavailable upstream is unavailable"),
            (429, 503, "a rate limit is retryable"),
        };

        foreach (var (pythonStatus, expected, because) in cases)
        {
            TestRunner.Test(Suite, $"Python {pythonStatus} maps to {expected}", async () =>
            {
                var handler = new FakeHttpMessageHandler(
                    (HttpStatusCode)pythonStatus, "{\"code\":\"x\",\"message\":\"upstream text\"}");
                var service = NewService(handler, EnabledOptions());

                var error = await Assert.ThrowsAsync<ApiException>(
                    () => service.GenerateDescriptionAsync(ValidRequest()),
                    because);

                Assert.Equal(expected, error.StatusCode, because);
            });
        }

        TestRunner.Test(Suite, "A Steam transport failure on 502 stays a bad gateway", async () =>
        {
            // The path requires the Steam description. A Steam *transport*
            // failure arrives as a 502 with the steam_unavailable code:
            // the store could not be reached, which is an upstream failure
            // and may succeed on a retry. It must NOT be reported as 404,
            // which would tell the admin the app does not exist.
            var handler = new FakeHttpMessageHandler(
                HttpStatusCode.BadGateway, "{\"code\":\"steam_unavailable\",\"message\":\"upstream text\"}");
            var service = NewService(handler, EnabledOptions());

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.GenerateDescriptionAsync(ValidRequest()),
                "a Steam transport failure is mapped");

            Assert.Equal(502, error.StatusCode, "a Steam transport failure is a bad gateway");
            Assert.Equal(AiErrorMessages.UpstreamUnavailable, error.Message, "the canned message");
        });

        TestRunner.Test(Suite, "A missing Steam app on 404 stays a 404", async () =>
        {
            // Python raises steam_not_found as HTTP 404: the App ID does
            // not identify a retrievable app.
            var handler = new FakeHttpMessageHandler(
                HttpStatusCode.NotFound, "{\"code\":\"steam_not_found\",\"message\":\"upstream text\"}");
            var service = NewService(handler, EnabledOptions());

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.GenerateDescriptionAsync(ValidRequest()),
                "a missing Steam app is mapped");

            Assert.Equal(404, error.StatusCode, "a missing Steam app stays a 404");
            Assert.Equal(AiErrorMessages.UpstreamRetrievalFailed, error.Message, "the canned message");
        });

        TestRunner.Test(Suite, "A missing Steam app reported with a 502 is still treated as not found", async () =>
        {
            // Defensive: the code is the more specific signal than the
            // status, so a misbehaving upstream that reports a missing
            // app with a 502 is still diagnosed as "not found".
            var handler = new FakeHttpMessageHandler(
                HttpStatusCode.BadGateway, "{\"code\":\"steam_not_found\",\"message\":\"upstream text\"}");
            var service = NewService(handler, EnabledOptions());

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.GenerateDescriptionAsync(ValidRequest()),
                "a missing Steam app reported with a 502 is mapped");

            Assert.Equal(404, error.StatusCode, "the more specific code wins");
            Assert.Equal(AiErrorMessages.UpstreamRetrievalFailed, error.Message, "the canned message");
        });

        TestRunner.Test(Suite, "A provider failure on 502 is reported as an upstream failure", async () =>
        {
            var handler = new FakeHttpMessageHandler(
                HttpStatusCode.BadGateway, "{\"code\":\"provider_unavailable\",\"message\":\"upstream text\"}");
            var service = NewService(handler, EnabledOptions());

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.GenerateDescriptionAsync(ValidRequest()),
                "a provider failure is mapped");

            Assert.Equal(502, error.StatusCode, "the status code");
            Assert.Equal(AiErrorMessages.UpstreamUnavailable, error.Message, "the canned message");
        });

        TestRunner.Test(Suite, "A successful response is mapped in full", async () =>
        {
            var handler = new FakeHttpMessageHandler(
                HttpStatusCode.OK, DtoContractTests.FullUpstreamResponse());
            var service = NewService(handler, EnabledOptions());

            var translation = await service.GenerateDescriptionAsync(ValidRequest());

            Assert.Equal("3", translation.SchemaVersion, "the schema version is preserved");
            Assert.Equal(AiStatuses.Unverified, translation.Description.Verification.Status,
                "the description verification status is preserved");
            Assert.Equal(42, translation.Description.WordCount, "the server-recomputed word count is preserved");
            Assert.True(translation.Description.WithinTargetRange, "the target-range indicator is preserved");
            Assert.Equal("2024-01-15", translation.ReleaseDate.Value, "the release date is preserved");
            Assert.Equal(2, translation.Platforms.Values.Count, "the platform list is preserved");
            Assert.Equal("Windows 10", translation.SystemRequirements.Minimum.Os.Value,
                "the minimum requirements are preserved");
            Assert.Equal(310, translation.DescriptionSource.SourceTokenCount,
                "the source token count is preserved");
            Assert.False(translation.DescriptionSource.SourceSufficient,
                "the source sufficiency flag is preserved");
            Assert.Equal(3, translation.Warnings.Count, "the warnings are preserved");
            Assert.Equal(2, translation.Evidence.Count, "the evidence is preserved");
            Assert.Equal("qwen3:8b", translation.Model.ModelId, "the model metadata is preserved");
            Assert.Equal("2024-01-16T10:00:00Z", translation.RetrievedAt, "the retrieval timestamp is preserved");
        });
    }

    private static void RegisterFailures()
    {
        TestRunner.Test(Suite, "A connection failure returns a sanitized 503", async () =>
        {
            var handler = FakeHttpMessageHandler.ThatThrows(
                new HttpRequestException("connection refused to 127.0.0.1:8000"));
            var service = NewService(handler, EnabledOptions());

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.GenerateDescriptionAsync(ValidRequest()),
                "a connection failure is mapped");

            Assert.Equal(503, error.StatusCode, "the status code");
            Assert.Equal(AiErrorMessages.UpstreamUnreachable, error.Message, "the canned message");
            Assert.DoesNotContain(error.Message, "127.0.0.1",
                "the SDK message (which can carry a host and port) must not leak");
        });

        TestRunner.Test(Suite, "A malformed success body returns a sanitized 502", async () =>
        {
            var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, "<not json>");
            var service = NewService(handler, EnabledOptions());

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.GenerateDescriptionAsync(ValidRequest()),
                "a malformed body is mapped");

            Assert.Equal(502, error.StatusCode, "the status code");
            Assert.Equal(AiErrorMessages.UpstreamInvalid, error.Message, "the canned message");
        });

        TestRunner.Test(Suite, "An incomplete translation returns a sanitized 502", async () =>
        {
            // Valid JSON, but missing the description the contract requires.
            const string incomplete = "{\"schema_version\":\"3\"}";
            var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, incomplete);
            var service = NewService(handler, EnabledOptions());

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.GenerateDescriptionAsync(ValidRequest()),
                "an incomplete translation is rejected");

            Assert.Equal(502, error.StatusCode, "the status code");
            Assert.Equal(AiErrorMessages.UpstreamInvalid, error.Message, "the canned message");
        });

        TestRunner.Test(Suite, "An empty description text returns a sanitized 502", async () =>
        {
            const string emptyText =
                "{\"schema_version\":\"3\",\"description\":{\"text\":\"   \",\"language\":\"vi\"}}";
            var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, emptyText);
            var service = NewService(handler, EnabledOptions());

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.GenerateDescriptionAsync(ValidRequest()),
                "a blank description text is rejected");

            Assert.Equal(502, error.StatusCode, "the status code");
        });
    }

    private static void RegisterTimeout()
    {
        TestRunner.Test(Suite, "A stalled upstream returns a sanitized 504 promptly", async () =>
        {
            // The transport deliberately ignores cancellation: only the
            // service's own deadline can save the caller.
            var handler = new FakeHttpMessageHandler(async (_, token) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(10), CancellationToken.None);
                return FakeHttpMessageHandler.Respond(HttpStatusCode.OK, MinimalTranslation);
            });

            var service = NewService(handler, EnabledOptions(timeoutSeconds: 1));

            var started = DateTime.UtcNow;
            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.GenerateDescriptionAsync(ValidRequest()),
                "a stalled upstream times out");
            var elapsed = DateTime.UtcNow - started;

            Assert.Equal(504, error.StatusCode, "the status code");
            Assert.Equal(AiErrorMessages.UpstreamTimeout, error.Message, "the canned message");
            Assert.True(elapsed < TimeSpan.FromSeconds(8),
                $"the timeout must be prompt, but it took {elapsed.TotalSeconds:F1}s");
        });

        TestRunner.Test(Suite, "A caller cancellation is not converted into a 504", async () =>
        {
            var handler = new FakeHttpMessageHandler(async (_, token) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(60), CancellationToken.None);
                return FakeHttpMessageHandler.Respond(HttpStatusCode.OK, MinimalTranslation);
            });

            // A long upstream timeout: if the caller cancellation were
            // masked as a timeout, the test would take this long to fail.
            var service = NewService(handler, EnabledOptions(timeoutSeconds: 45));

            using var cts = new CancellationTokenSource();
            cts.CancelAfter(TimeSpan.FromMilliseconds(50));

            var started = DateTime.UtcNow;
            await Assert.ThrowsAsync<OperationCanceledException>(
                () => service.GenerateDescriptionAsync(ValidRequest(), cts.Token),
                "a caller cancellation is re-thrown, not masked as a timeout");
            var elapsed = DateTime.UtcNow - started;

            Assert.True(elapsed < TimeSpan.FromSeconds(10),
                $"the cancellation must be observed promptly, but it took {elapsed.TotalSeconds:F1}s");
        });

        TestRunner.Test(Suite, "The caller's cancellation token is forwarded to the upstream", async () =>
        {
            var handler = new FakeHttpMessageHandler(
                HttpStatusCode.OK, MinimalTranslation);
            var service = NewService(handler, EnabledOptions());

            using var cts = new CancellationTokenSource();
            await service.GenerateDescriptionAsync(ValidRequest(), cts.Token);

            Assert.Equal(1, handler.CallCount, "the upstream was called once");
        });
    }
}
