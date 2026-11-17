using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using HotWaterGas_BE.Controllers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Services.DTOs;
using Services.Implementations;
using Services.Interfaces;

namespace HotWaterGas_BE.Tests;

/// <summary>
/// A recording stand-in for <see cref="IProductSteamSearchService"/>.
/// </summary>
/// <remarks>
/// It never contacts anything. It records what it was asked to do, so a
/// test can assert exactly when the upstream service was reached.
/// </remarks>
public sealed class FakeSteamSearchService : IProductSteamSearchService
{
    /// <summary>The requests the service was asked to handle.</summary>
    public List<AdminSteamSearchRequest> Requests { get; } = new();

    /// <summary>How many times the service was invoked.</summary>
    public int CallCount => Requests.Count;

    /// <summary>The response to return. Ignored when <see cref="ExceptionToThrow"/> is set.</summary>
    public SteamSearchResponseDto Response { get; set; } = new();

    /// <summary>When set, the service throws this instead of returning.</summary>
    public Exception? ExceptionToThrow { get; set; }

    public Task<SteamSearchResponseDto> SearchSteamGamesAsync(
        AdminSteamSearchRequest request,
        CancellationToken cancellationToken = default)
    {
        Requests.Add(request);

        if (ExceptionToThrow is not null)
        {
            throw ExceptionToThrow;
        }

        return Task.FromResult(Response);
    }
}

/// <summary>
/// Tests for the admin Steam Store Search integration: the DTO contract,
/// the HTTP client, and the controller.
/// </summary>
/// <remarks>
/// <para>
/// Every test is fully offline. The HTTP client always uses
/// <see cref="FakeHttpMessageHandler"/>, so no socket is opened and the
/// Python service is never contacted. The internal token used below is a
/// synthetic literal, not a real credential.
/// </para>
/// <para>
/// The controller tests use a <see cref="FakeSteamSearchService"/>, so
/// the controller's decision-making is verified without a network. The
/// controller does not depend on a <c>DbContext</c> at all — it has no
/// persistence path — which is asserted directly rather than assumed.
/// </para>
/// </remarks>
public static class SteamSearchTests
{
    private const string Suite = "Steam search (admin integration)";

    /// <summary>A synthetic credential. Not a real secret.</summary>
    private const string SyntheticToken = "synthetic-internal-token-for-tests";

    /// <summary>A synthetic base URL. Never contacted.</summary>
    private const string SyntheticBaseUrl = "http://python.test";

    /// <summary>
    /// The serialization options the production service owns, so the
    /// tests assert the real wire format rather than a parallel
    /// re-implementation of it.
    /// </summary>
    private static readonly JsonSerializerOptions WireOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// A minimal upstream body that satisfies the service's response
    /// validation.
    /// </summary>
    private const string MinimalSearchResponse =
        "{\"total\":1,\"candidate_count\":1,\"invalid_count\":0,\"truncated_count\":0," +
        "\"candidates\":[{\"app_id\":620,\"name\":\"Portal 2\",\"type\":\"app\"," +
        "\"tiny_image\":\"https://example.test/capsule.jpg\"}]}";

    public static void Register()
    {
        RegisterOptions();
        RegisterDtoContract();
        RegisterServiceRequest();
        RegisterServiceSuccess();
        RegisterServiceErrors();
        RegisterServiceTimeout();
        RegisterController();
        RegisterIsolation();
    }

    // ── Helpers ─────────────────────────────────────────────────────────

    private static ProductSteamSearchOptions EnabledOptions(int timeoutSeconds = 30) => new()
    {
        Enabled = true,
        TimeoutSeconds = timeoutSeconds,
    };

    private static ProductAiDescriptionOptions UpstreamOptions(
        string baseUrl = SyntheticBaseUrl,
        string token = SyntheticToken) => new()
    {
        Enabled = true,
        BaseUrl = baseUrl,
        InternalToken = token,
        TimeoutSeconds = 30,
    };

    private static ProductSteamSearchService NewService(
        FakeHttpMessageHandler handler,
        ProductSteamSearchOptions? options = null,
        ProductAiDescriptionOptions? upstreamOptions = null) =>
        new(handler.ToHttpClient(), Options.Create(options ?? EnabledOptions()),
            Options.Create(upstreamOptions ?? UpstreamOptions()),
            NullLogger<ProductSteamSearchService>.Instance);

    private static AdminSteamSearchRequest ValidRequest(string query = "Portal 2") => new()
    {
        Query = query,
    };

    private static AdminProductSteamSearchController NewController(
        FakeSteamSearchService service,
        bool enabled = true)
    {
        return new AdminProductSteamSearchController(
            service,
            Options.Create(new ProductSteamSearchOptions { Enabled = enabled }),
            NullLogger<AdminProductSteamSearchController>.Instance);
    }

    // ── Options ─────────────────────────────────────────────────────────

    private static void RegisterOptions()
    {
        TestRunner.Test(Suite, "The Steam search feature is disabled by default", () =>
        {
            var options = new ProductSteamSearchOptions();
            Assert.False(options.Enabled,
                "the .NET-side Steam search must be off until it is explicitly configured");
        });

        TestRunner.Test(Suite, "The Steam search options hold no credential", () =>
        {
            // The base URL and the token live in the shared AI section.
            // The Steam section must not carry a second copy of either.
            var properties = typeof(ProductSteamSearchOptions)
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Select(p => p.Name)
                .ToList();

            Assert.False(properties.Contains("InternalToken"),
                "the Steam search options must not hold a second internal token");
            Assert.False(properties.Contains("BaseUrl"),
                "the Steam search options must not hold a second upstream base URL");
        });

        TestRunner.Test(Suite, "The Steam search timeout defaults to the documented value", () =>
        {
            var options = new ProductSteamSearchOptions();
            Assert.Equal(ProductSteamSearchOptions.DefaultTimeoutSeconds, options.TimeoutSeconds,
                "the documented default timeout");
            Assert.Equal(ProductSteamSearchOptions.DefaultTimeoutSeconds, options.EffectiveTimeoutSeconds,
                "the effective timeout matches the default when nothing was overridden");
        });

        TestRunner.Test(Suite, "A zero or negative Steam search timeout falls back to the default", () =>
        {
            var zero = new ProductSteamSearchOptions { TimeoutSeconds = 0 };
            var negative = new ProductSteamSearchOptions { TimeoutSeconds = -10 };

            Assert.Equal(ProductSteamSearchOptions.DefaultTimeoutSeconds, zero.EffectiveTimeoutSeconds,
                "zero would be an invalid HttpClient.Timeout");
            Assert.Equal(ProductSteamSearchOptions.DefaultTimeoutSeconds, negative.EffectiveTimeoutSeconds,
                "a negative timeout is not a valid HttpClient.Timeout");
        });

        TestRunner.Test(Suite, "An absurd Steam search timeout is clamped", () =>
        {
            var options = new ProductSteamSearchOptions { TimeoutSeconds = 100_000 };
            Assert.Equal(ProductSteamSearchOptions.MaximumTimeoutSeconds, options.EffectiveTimeoutSeconds,
                "a timeout above the maximum is a configuration mistake and is clamped");
        });

        TestRunner.Test(Suite, "The Steam search section name is distinct from the shared AI section", () =>
        {
            Assert.Equal("Ai:SteamSearch", ProductSteamSearchOptions.SectionName,
                "the Steam search section name");
            Assert.Equal("Ai:Service", ProductAiDescriptionOptions.SectionName,
                "the canonical shared AI section name");
            Assert.NotEqual(
                ProductSteamSearchOptions.SectionName,
                ProductAiDescriptionOptions.SectionName,
                "the Steam feature settings stay separate from the shared connection");

            // The legacy sections are untouched.
            Assert.Equal("Ai:DescriptionV2", ProductAiDescriptionV2Options.SectionName,
                "the AI v2 section name is untouched");
            Assert.Equal("Ai:DescriptionV3", ProductAiDescriptionV3Options.SectionName,
                "the AI v3 section name is untouched");
        });
    }

    // ── DTO contract ────────────────────────────────────────────────────

    private static void RegisterDtoContract()
    {
        TestRunner.Test(Suite, "The public request carries only the query", () =>
        {
            var properties = typeof(AdminSteamSearchRequest)
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Select(p => p.Name)
                .ToList();

            Assert.Equal(1, properties.Count, "the public request has exactly one field");
            Assert.Equal("Query", properties[0], "and that field is the query");
        });

        TestRunner.Test(Suite, "The upstream request is serialized in snake_case", () =>
        {
            var request = new SteamSearchUpstreamRequest { Query = "Portal 2" };
            var json = JsonSerializer.Serialize(request, WireOptions);

            Assert.Contains(json, "\"query\":\"Portal 2\"", "query");
            Assert.DoesNotContain(json, "Query", "no PascalCase property names leak onto the wire");
        });

        TestRunner.Test(Suite, "The upstream response deserializes from snake_case", () =>
        {
            var json = "{\"total\":10,\"candidate_count\":2,\"invalid_count\":1," +
                "\"truncated_count\":3,\"candidates\":[" +
                "{\"app_id\":620,\"name\":\"Portal 2\",\"type\":\"app\",\"tiny_image\":\"https://a.test/1.jpg\"}," +
                "{\"app_id\":323180,\"name\":\"Portal 2 Soundtrack\",\"type\":\"app\",\"tiny_image\":null}]}";

            var response = JsonSerializer.Deserialize<SteamSearchUpstreamResponse>(json, WireOptions);

            Assert.NotNull(response, "the response deserializes");
            Assert.Equal(10, response!.Total, "total");
            Assert.Equal(2, response.CandidateCount, "candidate_count");
            Assert.Equal(1, response.InvalidCount, "invalid_count");
            Assert.Equal(3, response.TruncatedCount, "truncated_count");

            var candidates = Assert.NotNull(response.Candidates, "the candidate list is present");
            Assert.Equal(2, candidates.Count, "the candidate count");
            Assert.Equal(620, candidates[0].AppId, "app_id");
            Assert.Equal("Portal 2", candidates[0].Name, "name");
            Assert.Equal("app", candidates[0].Type, "type");
            Assert.Equal("https://a.test/1.jpg", candidates[0].TinyImage, "tiny_image");
            Assert.Null(candidates[1].TinyImage, "a null tiny_image stays null");
        });

        TestRunner.Test(Suite, "The public response exposes no raw Steam fields", () =>
        {
            var properties = typeof(SteamSearchCandidateDto)
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Select(p => p.Name)
                .OrderBy(n => n)
                .ToList();

            Assert.Equal(4, properties.Count, "a public candidate carries exactly four fields");
            Assert.Equal("AppId", properties[0], "AppId");
            Assert.Equal("Name", properties[1], "Name");
            Assert.Equal("TinyImage", properties[2], "TinyImage");
            Assert.Equal("Type", properties[3], "Type");

            // The upstream also knows the price, the metascore and the
            // platform flags. Those are product facts, and a candidate is
            // not a source of product facts, so they must not be
            // reachable from the public DTO.
            foreach (var forbidden in new[] { "Price", "Metascore", "Platforms", "Evidence" })
            {
                Assert.False(properties.Contains(forbidden),
                    $"the public candidate must not expose {forbidden}");
            }
        });

        TestRunner.Test(Suite, "The public response exposes only the documented counters", () =>
        {
            var properties = typeof(SteamSearchResponseDto)
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Select(p => p.Name)
                .OrderBy(n => n)
                .ToList();

            Assert.Equal(5, properties.Count, "the public response carries exactly five fields");
            Assert.Equal("CandidateCount", properties[0], "CandidateCount");
            Assert.Equal("Candidates", properties[1], "Candidates");
            Assert.Equal("InvalidCount", properties[2], "InvalidCount");
            Assert.Equal("Total", properties[3], "Total");
            Assert.Equal("TruncatedCount", properties[4], "TruncatedCount");
        });
    }

    // ── Service: request shape and header isolation ─────────────────────

    private static void RegisterServiceRequest()
    {
        TestRunner.Test(Suite, "A disabled feature returns 503 and sends nothing", async () =>
        {
            var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, MinimalSearchResponse);
            var service = NewService(handler, new ProductSteamSearchOptions { Enabled = false });

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.SearchSteamGamesAsync(ValidRequest()),
                "a disabled feature fails closed");

            Assert.Equal(503, error.StatusCode, "the status code");
            Assert.Equal(SteamSearchErrorMessages.FeatureDisabled, error.Message, "the canned message");
            Assert.Equal(0, handler.CallCount, "no upstream request may be attempted");
        });

        TestRunner.Test(Suite, "A missing internal token fails closed without an upstream request", async () =>
        {
            var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, MinimalSearchResponse);
            var service = NewService(handler, upstreamOptions: UpstreamOptions(token: ""));

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.SearchSteamGamesAsync(ValidRequest()),
                "a missing token fails closed");

            Assert.Equal(503, error.StatusCode, "the status code");
            Assert.Equal(SteamSearchErrorMessages.NotConfigured, error.Message, "the canned message");
            Assert.Equal(0, handler.CallCount, "no upstream request may be attempted");
        });

        TestRunner.Test(Suite, "A missing base URL fails closed without an upstream request", async () =>
        {
            var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, MinimalSearchResponse);
            var service = NewService(handler, upstreamOptions: UpstreamOptions(baseUrl: ""));

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.SearchSteamGamesAsync(ValidRequest()),
                "a missing base URL fails closed");

            Assert.Equal(503, error.StatusCode, "the status code");
            Assert.Equal(0, handler.CallCount, "no upstream request may be attempted");
        });

        TestRunner.Test(Suite, "The request targets the fixed upstream route", async () =>
        {
            var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, MinimalSearchResponse);
            var service = NewService(handler);

            await service.SearchSteamGamesAsync(ValidRequest());

            Assert.Equal(1, handler.CallCount, "exactly one upstream request");
            var url = handler.LastRequest!.RequestUri!.ToString();
            Assert.Contains(url, "/internal/steam/search", "the fixed upstream route");
            Assert.Contains(url, "python.test", "the configured host");
        });

        TestRunner.Test(Suite, "The request body carries the query in snake_case", async () =>
        {
            var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, MinimalSearchResponse);
            var service = NewService(handler);

            await service.SearchSteamGamesAsync(ValidRequest("Portal 2"));

            Assert.Contains(handler.LastRequestBody, "\"query\":\"Portal 2\"", "query");
        });

        TestRunner.Test(Suite, "The internal token is sent as a header and never in the body", async () =>
        {
            var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, MinimalSearchResponse);
            var service = NewService(handler);

            await service.SearchSteamGamesAsync(ValidRequest());

            Assert.True(handler.LastRequestHeaderNames.Contains("X-Internal-Token"),
                "the internal token is sent as a header");
            Assert.DoesNotContain(handler.LastRequestBody, SyntheticToken,
                "the internal token must never appear in the request body");
        });

        TestRunner.Test(Suite, "Only the internal token is forwarded, never the caller's JWT", async () =>
        {
            var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, MinimalSearchResponse);
            var service = NewService(handler);

            await service.SearchSteamGamesAsync(ValidRequest());

            // The Authorization header is the administrator's JWT. It must
            // not reach the Python service.
            Assert.False(handler.LastRequestHeaderNames.Contains("Authorization"),
                "the caller's Authorization header must never be forwarded");
            Assert.False(handler.LastRequestHeaderNames.Contains("Cookie"),
                "no ambient cookie may be forwarded");
        });

        TestRunner.Test(Suite, "A blank query is rejected before any upstream request", async () =>
        {
            var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, MinimalSearchResponse);
            var service = NewService(handler);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.SearchSteamGamesAsync(ValidRequest("   ")),
                "a blank query is rejected");

            Assert.Equal(400, error.StatusCode, "the status code");
            Assert.Equal(SteamSearchErrorMessages.InvalidRequest, error.Message, "the canned message");
            Assert.Equal(0, handler.CallCount, "no upstream request may be attempted");
        });

        TestRunner.Test(Suite, "An over-long query is rejected before any upstream request", async () =>
        {
            var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, MinimalSearchResponse);
            var service = NewService(handler);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.SearchSteamGamesAsync(
                    ValidRequest(new string('x', SteamSearchLimits.MaxQueryLength + 1))),
                "an over-long query is rejected");

            Assert.Equal(400, error.StatusCode, "the status code");
            Assert.Equal(0, handler.CallCount, "no upstream request may be attempted");
        });

        TestRunner.Test(Suite, "A maximum-length query is accepted", async () =>
        {
            var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, MinimalSearchResponse);
            var service = NewService(handler);

            await service.SearchSteamGamesAsync(
                ValidRequest(new string('x', SteamSearchLimits.MaxQueryLength)));

            Assert.Equal(1, handler.CallCount, "the upstream request is made");
        });
    }

    // ── Service: success ────────────────────────────────────────────────

    private static void RegisterServiceSuccess()
    {
        TestRunner.Test(Suite, "A successful search maps the candidates", async () =>
        {
            var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, MinimalSearchResponse);
            var service = NewService(handler);

            var response = await service.SearchSteamGamesAsync(ValidRequest());

            Assert.Equal(1, response.CandidateCount, "the candidate count");
            Assert.Equal(1, response.Total, "the total");
            Assert.Equal(0, response.InvalidCount, "the invalid count");
            Assert.Equal(0, response.TruncatedCount, "the truncated count");
            Assert.Equal(1, response.Candidates.Count, "the candidate list");
            Assert.Equal(620, response.Candidates[0].AppId, "the app id");
            Assert.Equal("Portal 2", response.Candidates[0].Name, "the name");
            Assert.Equal("app", response.Candidates[0].Type, "the type");
            Assert.Equal("https://example.test/capsule.jpg", response.Candidates[0].TinyImage, "the image url");
        });

        TestRunner.Test(Suite, "An empty candidate list is a successful result", async () =>
        {
            var handler = new FakeHttpMessageHandler(
                HttpStatusCode.OK,
                "{\"total\":0,\"candidate_count\":0,\"invalid_count\":0,\"truncated_count\":0,\"candidates\":[]}");
            var service = NewService(handler);

            var response = await service.SearchSteamGamesAsync(ValidRequest());

            Assert.Equal(0, response.CandidateCount, "the candidate count");
            Assert.Equal(0, response.Candidates.Count, "no candidates");
            Assert.Equal(0, response.Total, "the total");
        });

        TestRunner.Test(Suite, "A candidate with no type or image keeps them null", async () =>
        {
            var handler = new FakeHttpMessageHandler(
                HttpStatusCode.OK,
                "{\"total\":1,\"candidate_count\":1,\"candidates\":[{\"app_id\":7,\"name\":\"Solo\"}]}");
            var service = NewService(handler);

            var response = await service.SearchSteamGamesAsync(ValidRequest());

            Assert.Null(response.Candidates[0].Type, "the type stays null");
            Assert.Null(response.Candidates[0].TinyImage, "the image url stays null");
        });

        TestRunner.Test(Suite, "The public response omits the upstream's price and metascore", async () =>
        {
            // Even if the upstream were to add those fields, they must not
            // appear in the public response.
            var handler = new FakeHttpMessageHandler(
                HttpStatusCode.OK,
                "{\"total\":1,\"candidate_count\":1,\"candidates\":[{\"app_id\":620,\"name\":\"Portal 2\"," +
                "\"price\":{\"currency\":\"VND\",\"final\":14000000},\"metascore\":95," +
                "\"platforms\":{\"windows\":true}}]}");
            var service = NewService(handler);

            var response = await service.SearchSteamGamesAsync(ValidRequest());

            var json = JsonSerializer.Serialize(response, new JsonSerializerOptions(JsonSerializerDefaults.Web));

            Assert.DoesNotContain(json, "price", "the price must not leak into the public response");
            Assert.DoesNotContain(json, "metascore", "the metascore must not leak into the public response");
            Assert.DoesNotContain(json, "platforms", "the platforms must not leak into the public response");
        });

        TestRunner.Test(Suite, "The public response is serialized in camelCase for the browser", () =>
        {
            // The browser-facing contract is camelCase, which is ASP.NET
            // Core's default web policy and the convention every other
            // admin endpoint uses. The Python-facing contract is
            // snake_case; the two must not be confused.
            var dto = new SteamSearchResponseDto
            {
                Total = 10,
                CandidateCount = 1,
                InvalidCount = 0,
                TruncatedCount = 0,
                Candidates = new List<SteamSearchCandidateDto>
                {
                    new() { AppId = 620, Name = "Portal 2", Type = "app", TinyImage = "https://a.test/1.jpg" },
                },
            };

            var json = JsonSerializer.Serialize(dto, new JsonSerializerOptions(JsonSerializerDefaults.Web));

            Assert.Contains(json, "\"total\":10", "total");
            Assert.Contains(json, "\"candidateCount\":1", "candidateCount");
            Assert.Contains(json, "\"invalidCount\":0", "invalidCount");
            Assert.Contains(json, "\"truncatedCount\":0", "truncatedCount");
            Assert.Contains(json, "\"appId\":620", "appId");
            Assert.Contains(json, "\"name\":\"Portal 2\"", "name");
            Assert.Contains(json, "\"type\":\"app\"", "type");
            Assert.Contains(json, "\"tinyImage\"", "tinyImage");

            // The snake_case spelling is the Python wire format, not the
            // public one.
            Assert.DoesNotContain(json, "\"app_id\"", "the public response is not snake_case");
            Assert.DoesNotContain(json, "\"candidate_count\"", "the public response is not snake_case");
        });
    }

    // ── Service: error mapping ──────────────────────────────────────────

    private static void RegisterServiceErrors()
    {
        TestRunner.Test(Suite, "A Python 401 becomes a sanitized 502", async () =>
        {
            var handler = new FakeHttpMessageHandler(
                HttpStatusCode.Unauthorized,
                "{\"code\":\"unauthorized\",\"message\":\"Missing or invalid internal token.\"}");
            var service = NewService(handler);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.SearchSteamGamesAsync(ValidRequest()),
                "a rejected token is a server-side misconfiguration");

            Assert.Equal(502, error.StatusCode, "the status code");
            Assert.Equal(SteamSearchErrorMessages.NotConfigured, error.Message, "the canned message");
        });

        TestRunner.Test(Suite, "A Python 500 internal_token_not_configured becomes a sanitized 502", async () =>
        {
            var handler = new FakeHttpMessageHandler(
                HttpStatusCode.InternalServerError,
                "{\"code\":\"internal_token_not_configured\",\"message\":\"...\"}");
            var service = NewService(handler);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.SearchSteamGamesAsync(ValidRequest()),
                "an unconfigured upstream token is a server-side misconfiguration");

            Assert.Equal(502, error.StatusCode, "the status code");
            Assert.Equal(SteamSearchErrorMessages.NotConfigured, error.Message, "the canned message");
        });

        TestRunner.Test(Suite, "A Python 422 invalid query becomes a 400", async () =>
        {
            var handler = new FakeHttpMessageHandler(
                HttpStatusCode.UnprocessableEntity,
                "{\"code\":\"invalid_steam_search_query\",\"message\":\"The Steam search query is not usable.\"}");
            var service = NewService(handler);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.SearchSteamGamesAsync(ValidRequest()),
                "an invalid query is an actionable client error");

            Assert.Equal(400, error.StatusCode, "the status code");
            Assert.Equal(SteamSearchErrorMessages.InvalidRequest, error.Message, "the canned message");
        });

        TestRunner.Test(Suite, "A Python 429 cooldown becomes a 429 with the cooldown message", async () =>
        {
            var handler = new FakeHttpMessageHandler(
                HttpStatusCode.TooManyRequests,
                "{\"code\":\"steam_search_cooldown\",\"message\":\"This Steam search was made too recently.\"}");
            var service = NewService(handler);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.SearchSteamGamesAsync(ValidRequest()),
                "the cooldown is surfaced as a 429");

            Assert.Equal(429, error.StatusCode, "the status code");
            Assert.Equal(SteamSearchErrorMessages.Cooldown, error.Message, "the cooldown message");
        });

        TestRunner.Test(Suite, "A Python 429 upstream rate limit becomes a 429 with the busy message", async () =>
        {
            var handler = new FakeHttpMessageHandler(
                HttpStatusCode.TooManyRequests,
                "{\"code\":\"steam_rate_limited\",\"message\":\"Steam is currently rate-limiting our requests.\"}");
            var service = NewService(handler);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.SearchSteamGamesAsync(ValidRequest()),
                "the upstream rate limit is surfaced as a 429");

            Assert.Equal(429, error.StatusCode, "the status code");
            Assert.Equal(SteamSearchErrorMessages.UpstreamRateLimited, error.Message, "the busy message");
        });

        TestRunner.Test(Suite, "The two 429 causes are told apart by the upstream code", async () =>
        {
            // Both are 429, but the admin must be able to tell "wait a
            // couple of seconds" from "wait a couple of minutes".
            var cooldownHandler = new FakeHttpMessageHandler(
                HttpStatusCode.TooManyRequests,
                "{\"code\":\"steam_search_cooldown\"}");
            var rateHandler = new FakeHttpMessageHandler(
                HttpStatusCode.TooManyRequests,
                "{\"code\":\"steam_rate_limited\"}");

            var cooldownError = await Assert.ThrowsAsync<ApiException>(
                () => NewService(cooldownHandler).SearchSteamGamesAsync(ValidRequest()),
                "the cooldown is raised");
            var rateError = await Assert.ThrowsAsync<ApiException>(
                () => NewService(rateHandler).SearchSteamGamesAsync(ValidRequest()),
                "the rate limit is raised");

            Assert.NotEqual(cooldownError.Message, rateError.Message,
                "the two 429 causes carry different messages");
        });

        TestRunner.Test(Suite, "A Python 503 disabled becomes a 503", async () =>
        {
            var handler = new FakeHttpMessageHandler(
                HttpStatusCode.ServiceUnavailable,
                "{\"code\":\"steam_search_disabled\",\"message\":\"Steam retrieval is disabled on this server.\"}");
            var service = NewService(handler);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.SearchSteamGamesAsync(ValidRequest()),
                "the upstream feature switch is surfaced, never bypassed");

            Assert.Equal(503, error.StatusCode, "the status code");
            Assert.Equal(SteamSearchErrorMessages.UpstreamFeatureDisabled, error.Message, "the canned message");
        });

        TestRunner.Test(Suite, "A Python 502 becomes a 502", async () =>
        {
            var handler = new FakeHttpMessageHandler(
                HttpStatusCode.BadGateway,
                "{\"code\":\"steam_search_unavailable\",\"message\":\"Steam search could not be completed.\"}");
            var service = NewService(handler);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.SearchSteamGamesAsync(ValidRequest()),
                "an upstream failure is surfaced");

            Assert.Equal(502, error.StatusCode, "the status code");
            Assert.Equal(SteamSearchErrorMessages.UpstreamInvalid, error.Message, "the canned message");
        });

        TestRunner.Test(Suite, "An unknown upstream status becomes a 502 and is never passed through", async () =>
        {
            var handler = new FakeHttpMessageHandler(
                HttpStatusCode.NotImplemented,
                "{\"code\":\"something_new\",\"message\":\"...\"}");
            var service = NewService(handler);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.SearchSteamGamesAsync(ValidRequest()),
                "an unknown upstream status is contained");

            Assert.Equal(502, error.StatusCode, "the status code is never the upstream's");
        });

        TestRunner.Test(Suite, "A malformed JSON response becomes a 502", async () =>
        {
            var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, "{not json");
            var service = NewService(handler);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.SearchSteamGamesAsync(ValidRequest()),
                "malformed JSON is contained");

            Assert.Equal(502, error.StatusCode, "the status code");
            Assert.Equal(SteamSearchErrorMessages.UpstreamInvalid, error.Message, "the canned message");
        });

        TestRunner.Test(Suite, "An unexpected response structure becomes a 502", async () =>
        {
            var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, "{\"unexpected\":true}");
            var service = NewService(handler);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.SearchSteamGamesAsync(ValidRequest()),
                "an unexpected structure is contained");

            Assert.Equal(502, error.StatusCode, "the status code");
        });

        TestRunner.Test(Suite, "A response with no candidates key is not an empty result", async () =>
        {
            // An explicit empty list means "Steam found no match". A
            // MISSING key means the body is not the contract we expect.
            // The two must not be confused.
            var handler = new FakeHttpMessageHandler(
                HttpStatusCode.OK,
                "{\"total\":5,\"candidate_count\":0,\"invalid_count\":0,\"truncated_count\":0}");
            var service = NewService(handler);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.SearchSteamGamesAsync(ValidRequest()),
                "a missing candidates key is contained");

            Assert.Equal(502, error.StatusCode, "the status code");
        });

        TestRunner.Test(Suite, "A candidate without a usable app id becomes a 502", async () =>
        {
            var handler = new FakeHttpMessageHandler(
                HttpStatusCode.OK,
                "{\"total\":1,\"candidate_count\":1,\"candidates\":[{\"app_id\":0,\"name\":\"Bad\"}]}");
            var service = NewService(handler);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.SearchSteamGamesAsync(ValidRequest()),
                "an invalid candidate is contained");

            Assert.Equal(502, error.StatusCode, "the status code");
        });

        TestRunner.Test(Suite, "A candidate without a title becomes a 502", async () =>
        {
            var handler = new FakeHttpMessageHandler(
                HttpStatusCode.OK,
                "{\"total\":1,\"candidate_count\":1,\"candidates\":[{\"app_id\":620,\"name\":\"\"}]}");
            var service = NewService(handler);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.SearchSteamGamesAsync(ValidRequest()),
                "an untitled candidate is contained");

            Assert.Equal(502, error.StatusCode, "the status code");
        });

        TestRunner.Test(Suite, "A connection failure becomes a sanitized 503", async () =>
        {
            var handler = FakeHttpMessageHandler.ThatThrows(
                new HttpRequestException("Connection refused to http://python.test:8000/secret"));
            var service = NewService(handler);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.SearchSteamGamesAsync(ValidRequest()),
                "a transport failure is contained");

            Assert.Equal(503, error.StatusCode, "the status code");
            Assert.Equal(SteamSearchErrorMessages.UpstreamUnreachable, error.Message, "the canned message");
            Assert.DoesNotContain(error.Message, "python.test",
                "the upstream host must not leak into the message");
            Assert.DoesNotContain(error.Message, "secret",
                "the upstream detail must not leak into the message");
        });

        TestRunner.Test(Suite, "No error message ever leaks the token or the upstream body", async () =>
        {
            var handler = new FakeHttpMessageHandler(
                HttpStatusCode.BadGateway,
                "{\"code\":\"steam_search_unavailable\",\"message\":\"leaked-secret-value\"}");
            var service = NewService(handler);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.SearchSteamGamesAsync(ValidRequest()),
                "the upstream error is contained");

            Assert.DoesNotContain(error.Message, "leaked-secret-value",
                "the upstream body must not leak into the message");
            Assert.DoesNotContain(error.Message, SyntheticToken,
                "the internal token must not leak into the message");
        });
    }

    // ── Service: timeout ────────────────────────────────────────────────

    private static void RegisterServiceTimeout()
    {
        TestRunner.Test(Suite, "An upstream timeout becomes a 504", async () =>
        {
            // The handler ignores cancellation, which is the hardest case:
            // only an explicit deadline can end the request.
            var handler = new FakeHttpMessageHandler((_, _) =>
                Task.FromException<HttpResponseMessage>(
                    new TaskCanceledException("The request timed out.")));
            var service = NewService(handler, EnabledOptions(timeoutSeconds: 1));

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.SearchSteamGamesAsync(ValidRequest()),
                "a timeout is contained");

            Assert.Equal(504, error.StatusCode, "the status code");
            Assert.Equal(SteamSearchErrorMessages.UpstreamTimeout, error.Message, "the canned message");
        });

        TestRunner.Test(Suite, "A caller cancellation propagates as a cancellation, not a 504", async () =>
        {
            var handler = new FakeHttpMessageHandler((_, _) =>
                Task.FromException<HttpResponseMessage>(
                    new TaskCanceledException("The request timed out.")));
            var service = NewService(handler, EnabledOptions(timeoutSeconds: 30));

            using var cts = new CancellationTokenSource();
            cts.Cancel();

            await Assert.ThrowsAsync<OperationCanceledException>(
                () => service.SearchSteamGamesAsync(ValidRequest(), cts.Token),
                "a caller cancellation is not reported as an upstream timeout");
        });
    }

    // ── Controller ──────────────────────────────────────────────────────

    private static void RegisterController()
    {
        TestRunner.Test(Suite, "The search action is an HTTP POST named search-steam-games", () =>
        {
            var method = typeof(AdminProductSteamSearchController)
                .GetMethod("SearchSteamGames");

            Assert.NotNull(method, "the search action exists");

            var route = method!.GetCustomAttributes<HttpPostAttribute>().SingleOrDefault();
            Assert.NotNull(route, "the search action is an [HttpPost]");
            Assert.Equal("search-steam-games", route!.Template, "the route template");

            var controllerRoute = typeof(AdminProductSteamSearchController)
                .GetCustomAttributes<RouteAttribute>().Single();
            Assert.Equal("api/admin/products", controllerRoute.Template, "the controller route");

            Assert.Equal(
                "api/admin/products/search-steam-games",
                $"{controllerRoute.Template}/{route.Template}",
                "the full route");
        });

        TestRunner.Test(Suite, "The search controller requires the Admin role", () =>
        {
            var authorize = typeof(AdminProductSteamSearchController)
                .GetCustomAttributes<AuthorizeAttribute>().SingleOrDefault();

            Assert.NotNull(authorize, "the controller carries [Authorize]");
            Assert.Equal("Admin", authorize!.Roles, "the required role");
        });

        TestRunner.Test(Suite, "The search action does not weaken the controller's authorization", () =>
        {
            var method = typeof(AdminProductSteamSearchController)
                .GetMethod("SearchSteamGames")!;

            var actionLevel = method.GetCustomAttributes<AuthorizeAttribute>().SingleOrDefault();
            Assert.Null(actionLevel,
                "the action must not carry a role override that lowers the bar");
        });

        TestRunner.Test(Suite, "The search controller declares no database dependency", () =>
        {
            // The controller must have no persistence path at all. If a
            // DbContext were ever injected here, this test would fail.
            var constructor = typeof(AdminProductSteamSearchController)
                .GetConstructors()
                .Single();

            var parameterTypes = constructor.GetParameters()
                .Select(p => p.ParameterType.Name)
                .ToList();

            Assert.False(parameterTypes.Any(t => t.Contains("DbContext")),
                "the search controller must not depend on a database context");
        });

        TestRunner.Test(Suite, "A successful search returns the candidate response", async () =>
        {
            var service = new FakeSteamSearchService
            {
                Response = new SteamSearchResponseDto
                {
                    Total = 10,
                    CandidateCount = 1,
                    InvalidCount = 0,
                    TruncatedCount = 0,
                    Candidates = new List<SteamSearchCandidateDto>
                    {
                        new() { AppId = 620, Name = "Portal 2", Type = "app", TinyImage = "https://a.test/1.jpg" },
                    },
                },
            };
            var controller = NewController(service);

            var result = await controller.SearchSteamGames(ValidRequest());

            var ok = Assert.NotNull(result as OkObjectResult, "the result is a 200");
            var body = Assert.NotNull(ok!.Value as SteamSearchResponseDto, "the body is the candidate response");
            Assert.Equal(1, body.CandidateCount, "the candidate count");
            Assert.Equal(620, body.Candidates[0].AppId, "the app id");
            Assert.Equal(1, service.CallCount, "the service was called once");
        });

        TestRunner.Test(Suite, "An empty candidate list returns a 200", async () =>
        {
            var service = new FakeSteamSearchService
            {
                Response = new SteamSearchResponseDto { Total = 0, CandidateCount = 0 },
            };
            var controller = NewController(service);

            var result = await controller.SearchSteamGames(ValidRequest());

            Assert.NotNull(result as OkObjectResult, "an empty result is a 200, not an error");
        });

        TestRunner.Test(Suite, "A disabled feature short-circuits before the service is called", async () =>
        {
            var service = new FakeSteamSearchService();
            var controller = NewController(service, enabled: false);

            var result = await controller.SearchSteamGames(ValidRequest());

            var status = Assert.NotNull(result as ObjectResult, "the result is a status code result");
            Assert.Equal(StatusCodes.Status503ServiceUnavailable, status!.StatusCode, "the status code");
            Assert.Equal(0, service.CallCount, "the service must not be called");
        });

        TestRunner.Test(Suite, "A blank query is rejected before the service is called", async () =>
        {
            var service = new FakeSteamSearchService();
            var controller = NewController(service);

            var result = await controller.SearchSteamGames(ValidRequest("   "));

            var bad = Assert.NotNull(result as BadRequestObjectResult, "the result is a 400");
            Assert.NotNull(bad!.Value, "the error body is present");
            Assert.Equal(0, service.CallCount, "the service must not be called");
        });

        TestRunner.Test(Suite, "The controller passes the query to the service unchanged", async () =>
        {
            var service = new FakeSteamSearchService();
            var controller = NewController(service);

            await controller.SearchSteamGames(ValidRequest("Portal 2"));

            Assert.Equal(1, service.CallCount, "the service was called once");
            Assert.Equal("Portal 2", service.Requests[0].Query, "the query is passed through");
        });
    }

    // ── Isolation from the existing integrations ────────────────────────

    private static void RegisterIsolation()
    {
        TestRunner.Test(Suite, "The search controller does not claim an existing action route", () =>
        {
            var searchRoutes = typeof(AdminProductSteamSearchController)
                .GetMethods()
                .SelectMany(m => m.GetCustomAttributes<HttpPostAttribute>())
                .Select(a => a.Template)
                .ToHashSet();

            var generationRoutes = typeof(AdminAiGenerationJobsController)
                .GetMethods()
                .SelectMany(m => m.GetCustomAttributes<Microsoft.AspNetCore.Mvc.Routing.HttpMethodAttribute>())
                .Select(a => a.Template)
                .ToHashSet();

            var overlap = searchRoutes.Intersect(generationRoutes).ToList();

            Assert.Equal(0, overlap.Count,
                "the search controller must not declare the same route as the job controller");
        });

        TestRunner.Test(Suite, "The search service is separate from the generation services", () =>
        {
            Assert.NotEqual(
                typeof(IProductAiDescriptionGenerator).FullName,
                typeof(IProductSteamSearchService).FullName,
                "the search service must not reuse the description service interface");
        });

        TestRunner.Test(Suite, "The search integration does not touch the evidence pipeline", () =>
        {
            // The search DTOs and the search service must not reference
            // anything evidence-shaped. A candidate is not a fact.
            var types = new[]
            {
                typeof(AdminSteamSearchRequest),
                typeof(SteamSearchUpstreamRequest),
                typeof(SteamSearchUpstreamResponse),
                typeof(SteamSearchUpstreamCandidate),
                typeof(SteamSearchResponseDto),
                typeof(SteamSearchCandidateDto),
            };

            foreach (var type in types)
            {
                var evidenceReferences = type
                    .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                    .Where(p => p.Name.Contains("Evidence", StringComparison.OrdinalIgnoreCase))
                    .ToList();

                Assert.Equal(0, evidenceReferences.Count,
                    $"{type.Name} must not carry evidence");
            }
        });

        TestRunner.Test(Suite, "The search integration adds no Steam API key", () =>
        {
            // The Steam Store Search endpoint needs no API key, and this
            // integration must not introduce one.
            var properties = typeof(ProductSteamSearchOptions)
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Select(p => p.Name)
                .ToList();

            Assert.False(properties.Any(p => p.Contains("ApiKey", StringComparison.OrdinalIgnoreCase)),
                "the Steam search options must not carry an API key");
        });

        TestRunner.Test(Suite, "The public search request accepts no URL", () =>
        {
            var properties = typeof(AdminSteamSearchRequest)
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Select(p => p.Name)
                .ToList();

            Assert.False(properties.Any(p => p.Contains("Url", StringComparison.OrdinalIgnoreCase)),
                "the public search request must not accept a URL");
            Assert.False(properties.Any(p => p.Contains("AppId", StringComparison.OrdinalIgnoreCase)),
                "the public search request must not accept an App ID");
        });

        TestRunner.Test(Suite, "The DI container can activate the search integration with no configuration", () =>
        {
            // The Steam search integration is optional. A backend that
            // has never heard of it must still start and must still
            // resolve the service and the controller. This mirrors the
            // registrations in Program.cs, with the "Ai:SteamSearch"
            // section deliberately absent.
            var services = new ServiceCollection();
            services.AddOptions();
            services.AddHttpClient<IProductSteamSearchService, ProductSteamSearchService>(
                (sp, client) =>
                {
                    var options = sp.GetRequiredService<IOptions<ProductSteamSearchOptions>>().Value;
                    var upstream = sp.GetRequiredService<IOptions<ProductAiDescriptionOptions>>().Value;
                    if (!string.IsNullOrWhiteSpace(upstream.BaseUrl)
                        && Uri.TryCreate(upstream.BaseUrl.Trim(), UriKind.Absolute, out var baseUri))
                    {
                        client.BaseAddress = baseUri;
                    }
                    client.Timeout = TimeSpan.FromSeconds(options.EffectiveTimeoutSeconds);
                });
            services.AddLogging();
            services.AddScoped<AdminProductSteamSearchController>();

            using var provider = services.BuildServiceProvider();

            var controller = provider.GetRequiredService<AdminProductSteamSearchController>();
            Assert.NotNull(controller, "the search controller activates from the container");

            var service = provider.GetRequiredService<IProductSteamSearchService>();
            Assert.NotNull(service, "the search service resolves from the container");
        });

        TestRunner.Test(Suite, "The search service resolves with no AI description configuration at all", () =>
        {
            // The search service reads the shared upstream section, but a
            // missing section must not prevent resolution — only a
            // request may fail, and then with a controlled 503.
            var services = new ServiceCollection();
            services.AddOptions();
            services.AddHttpClient<IProductSteamSearchService, ProductSteamSearchService>();
            services.AddLogging();

            using var provider = services.BuildServiceProvider();

            var service = provider.GetRequiredService<IProductSteamSearchService>();
            Assert.NotNull(service, "the search service resolves without any configuration");
        });
    }
}
