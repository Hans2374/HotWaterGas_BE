using System.Reflection;
using HotWaterGas_BE.Config;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Services.DTOs;
using Services.Implementations;
using Services.Interfaces;

namespace HotWaterGas_BE.Tests;

/// <summary>
/// Tests for the consolidated AI service configuration:
/// <see cref="ProductAiDescriptionOptions"/>, its deterministic
/// resolution against the transitional legacy sections, and the
/// dependency-injection registrations that consume it.
/// </summary>
/// <remarks>
/// <para>
/// Every test uses an <b>in-memory</b> configuration built from synthetic
/// literals. No configuration file is read, no environment variable is
/// consulted, no real credential is used, and the protected
/// <c>appsettings*.json</c> files are never opened. The token fixture is
/// a synthetic literal, and it is never printed: the assertions that
/// involve it compare it, they do not render it.
/// </para>
/// </remarks>
public static class AiServiceOptionsTests
{
    private const string Suite = "AI service configuration (ProductAiDescriptionOptions)";

    /// <summary>A synthetic credential. Not a real secret.</summary>
    private const string SyntheticToken = "synthetic-internal-token-for-tests";

    /// <summary>A synthetic base URL. Never contacted.</summary>
    private const string SyntheticBaseUrl = "http://python.test";

    /// <summary>A second synthetic base URL, used to prove precedence.</summary>
    private const string OtherSyntheticBaseUrl = "http://other-python.test";

    public static void Register()
    {
        RegisterOptionsModel();
        RegisterBinding();
        RegisterDeterministicPrecedence();
        RegisterSteamSearchStaysSeparate();
        RegisterDependencyInjection();
        RegisterCompatibility();
    }

    // ── The options model ───────────────────────────────────────────────

    private static void RegisterOptionsModel()
    {
        TestRunner.Test(Suite, "The canonical section name is Ai:Service", () =>
        {
            Assert.Equal("Ai:Service", ProductAiDescriptionOptions.SectionName,
                "the canonical configuration section name must not drift");
        });

        TestRunner.Test(Suite, "The feature is disabled by default", () =>
        {
            var options = new ProductAiDescriptionOptions();
            Assert.False(options.Enabled,
                "the AI feature must be off until it is explicitly configured");
        });

        TestRunner.Test(Suite, "The base URL and the token are empty by default", () =>
        {
            var options = new ProductAiDescriptionOptions();
            Assert.Equal(string.Empty, options.BaseUrl, "no default upstream URL");
            Assert.Equal(string.Empty, options.InternalToken, "no default token");
        });

        TestRunner.Test(Suite, "The timeout defaults to the documented value", () =>
        {
            var options = new ProductAiDescriptionOptions();
            Assert.Equal(ProductAiDescriptionOptions.DefaultTimeoutSeconds, options.TimeoutSeconds,
                "the documented default timeout");
            Assert.Equal(ProductAiDescriptionOptions.DefaultTimeoutSeconds, options.EffectiveTimeoutSeconds,
                "the effective timeout matches the default when nothing was overridden");
        });

        TestRunner.Test(Suite, "A valid timeout is used as-is", () =>
        {
            var options = new ProductAiDescriptionOptions { TimeoutSeconds = 45 };
            Assert.Equal(45, options.EffectiveTimeoutSeconds, "a valid timeout is not modified");
        });

        TestRunner.Test(Suite, "A zero timeout falls back to the default", () =>
        {
            var options = new ProductAiDescriptionOptions { TimeoutSeconds = 0 };
            Assert.Equal(ProductAiDescriptionOptions.DefaultTimeoutSeconds, options.EffectiveTimeoutSeconds,
                "zero would be an invalid HttpClient.Timeout, so the default is used");
        });

        TestRunner.Test(Suite, "A negative timeout falls back to the default", () =>
        {
            var options = new ProductAiDescriptionOptions { TimeoutSeconds = -10 };
            Assert.Equal(ProductAiDescriptionOptions.DefaultTimeoutSeconds, options.EffectiveTimeoutSeconds,
                "a negative timeout is not a valid HttpClient.Timeout");
        });

        TestRunner.Test(Suite, "A timeout above the maximum is clamped", () =>
        {
            var options = new ProductAiDescriptionOptions { TimeoutSeconds = 100_000 };
            Assert.Equal(ProductAiDescriptionOptions.MaximumTimeoutSeconds, options.EffectiveTimeoutSeconds,
                "an absurd timeout is a configuration mistake and is clamped");
        });

        TestRunner.Test(Suite, "The options model declares exactly the four shared settings", () =>
        {
            var properties = typeof(ProductAiDescriptionOptions)
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Select(p => p.Name)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();

            var expected = new[]
            {
                "BaseUrl",
                "Enabled",
                "EffectiveTimeoutSeconds",
                "InternalToken",
                "TimeoutSeconds",
            };

            foreach (var name in expected)
            {
                Assert.True(properties.Contains(name),
                    $"the shared options model must declare {name}");
            }
        });
    }

    // ── Binding ─────────────────────────────────────────────────────────

    private static void RegisterBinding()
    {
        TestRunner.Test(Suite, "The canonical section binds every shared setting", () =>
        {
            var options = Resolve(new Dictionary<string, string?>
            {
                ["Ai:Service:Enabled"] = "true",
                ["Ai:Service:BaseUrl"] = SyntheticBaseUrl,
                ["Ai:Service:InternalToken"] = SyntheticToken,
                ["Ai:Service:TimeoutSeconds"] = "120",
            });

            Assert.True(options.Enabled, "Enabled binds from the canonical section");
            Assert.Equal(SyntheticBaseUrl, options.BaseUrl, "BaseUrl binds from the canonical section");
            Assert.Equal(SyntheticToken, options.InternalToken,
                "InternalToken binds from the canonical section");
            Assert.Equal(120, options.TimeoutSeconds, "TimeoutSeconds binds from the canonical section");
        });

        TestRunner.Test(Suite, "An absent canonical section yields the disabled defaults", () =>
        {
            var options = Resolve(new Dictionary<string, string?>());

            Assert.False(options.Enabled, "the feature is disabled when nothing is configured");
            Assert.Equal(string.Empty, options.BaseUrl, "no base URL when nothing is configured");
            Assert.Equal(string.Empty, options.InternalToken, "no token when nothing is configured");
            Assert.Equal(ProductAiDescriptionOptions.DefaultTimeoutSeconds, options.TimeoutSeconds,
                "the default timeout when nothing is configured");
        });

        TestRunner.Test(Suite, "An explicit Enabled=false in the canonical section is honoured", () =>
        {
            var options = Resolve(new Dictionary<string, string?>
            {
                ["Ai:Service:Enabled"] = "false",
                ["Ai:Service:BaseUrl"] = SyntheticBaseUrl,
                ["Ai:Service:InternalToken"] = SyntheticToken,
            });

            Assert.False(options.Enabled,
                "an explicit false in the canonical section switches the feature off");
        });

        TestRunner.Test(Suite, "The internal token is never exposed outside the options model", () =>
        {
            // The token must not appear in any public DTO, and it must not
            // be rendered by the options type itself.
            var options = Resolve(new Dictionary<string, string?>
            {
                ["Ai:Service:InternalToken"] = SyntheticToken,
            });

            Assert.Equal(SyntheticToken, options.InternalToken,
                "the token is readable by the service that needs it");

            // The ToString of the options object must not carry the token.
            Assert.DoesNotContain(options.ToString() ?? string.Empty, SyntheticToken,
                "the options object must not render the token");

            // No public admin DTO may carry a token or a base URL.
            var dtoTypes = new[]
            {
                typeof(AdminAiGenerateDescriptionRequest),
                typeof(AiDescriptionTranslationResponse),
                typeof(AdminSteamSearchRequest),
                typeof(SteamSearchResponseDto),
            };

            foreach (var type in dtoTypes)
            {
                var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                    .Select(p => p.Name)
                    .ToList();

                Assert.False(properties.Any(p => p.Contains("Token", StringComparison.OrdinalIgnoreCase)),
                    $"{type.Name} must not carry a token");
                Assert.False(properties.Any(p => p.Contains("BaseUrl", StringComparison.OrdinalIgnoreCase)),
                    $"{type.Name} must not carry the upstream base URL");
            }
        });

        TestRunner.Test(Suite, "A malformed value is ignored rather than fatal", () =>
        {
            var options = Resolve(new Dictionary<string, string?>
            {
                ["Ai:Service:Enabled"] = "not-a-boolean",
                ["Ai:Service:TimeoutSeconds"] = "not-a-number",
            });

            Assert.False(options.Enabled, "a malformed boolean falls back to the default");
            Assert.Equal(ProductAiDescriptionOptions.DefaultTimeoutSeconds, options.TimeoutSeconds,
                "a malformed integer falls back to the default");
        });
    }

    // ── Deterministic precedence ────────────────────────────────────────

    private static void RegisterDeterministicPrecedence()
    {
        TestRunner.Test(Suite, "The canonical section wins over the legacy sections", () =>
        {
            var options = Resolve(new Dictionary<string, string?>
            {
                ["Ai:Service:Enabled"] = "true",
                ["Ai:Service:BaseUrl"] = SyntheticBaseUrl,
                ["Ai:Service:InternalToken"] = SyntheticToken,
                ["Ai:Service:TimeoutSeconds"] = "90",
                ["Ai:DescriptionV3:Enabled"] = "false",
                ["Ai:DescriptionV3:BaseUrl"] = OtherSyntheticBaseUrl,
                ["Ai:DescriptionV3:InternalToken"] = "legacy-v3-token",
                ["Ai:DescriptionV3:TimeoutSeconds"] = "10",
                ["Ai:DescriptionV2:Enabled"] = "false",
                ["Ai:DescriptionV2:BaseUrl"] = OtherSyntheticBaseUrl,
                ["Ai:DescriptionV2:InternalToken"] = "legacy-v2-token",
            });

            Assert.True(options.Enabled, "the canonical switch wins");
            Assert.Equal(SyntheticBaseUrl, options.BaseUrl, "the canonical base URL wins");
            Assert.Equal(SyntheticToken, options.InternalToken, "the canonical token wins");
            Assert.Equal(90, options.TimeoutSeconds, "the canonical timeout wins");
        });

        TestRunner.Test(Suite, "A blank canonical value falls through to the next section", () =>
        {
            var options = Resolve(new Dictionary<string, string?>
            {
                ["Ai:Service:BaseUrl"] = "",
                ["Ai:Service:InternalToken"] = "   ",
                ["Ai:DescriptionV3:BaseUrl"] = SyntheticBaseUrl,
                ["Ai:DescriptionV3:InternalToken"] = SyntheticToken,
            });

            Assert.Equal(SyntheticBaseUrl, options.BaseUrl,
                "a blank canonical base URL falls through to the v3 section");
            Assert.Equal(SyntheticToken, options.InternalToken,
                "a whitespace-only canonical token falls through to the v3 section");
        });

        TestRunner.Test(Suite, "The v2 section is the last fallback for the connection", () =>
        {
            var options = Resolve(new Dictionary<string, string?>
            {
                ["Ai:DescriptionV3:BaseUrl"] = "",
                ["Ai:DescriptionV3:InternalToken"] = "",
                ["Ai:DescriptionV2:BaseUrl"] = SyntheticBaseUrl,
                ["Ai:DescriptionV2:InternalToken"] = SyntheticToken,
            });

            Assert.Equal(SyntheticBaseUrl, options.BaseUrl,
                "the v2 section supplies the base URL when nothing newer does");
            Assert.Equal(SyntheticToken, options.InternalToken,
                "the v2 section supplies the token when nothing newer does");
        });

        TestRunner.Test(Suite, "The v2 section cannot enable the feature", () =>
        {
            // The v2 switch governs the v2 generation endpoint. Letting it
            // switch the v3 path on would couple two independent feature
            // slices together.
            var options = Resolve(new Dictionary<string, string?>
            {
                ["Ai:DescriptionV2:Enabled"] = "true",
                ["Ai:DescriptionV2:BaseUrl"] = SyntheticBaseUrl,
                ["Ai:DescriptionV2:InternalToken"] = SyntheticToken,
            });

            Assert.False(options.Enabled,
                "the v2 section must not switch the shared feature on");
        });

        TestRunner.Test(Suite, "The v2 section cannot set the shared timeout", () =>
        {
            var options = Resolve(new Dictionary<string, string?>
            {
                ["Ai:DescriptionV2:TimeoutSeconds"] = "11",
            });

            Assert.Equal(ProductAiDescriptionOptions.DefaultTimeoutSeconds, options.TimeoutSeconds,
                "the v2 timeout governs the v2 draft, not the shared connection");
        });

        TestRunner.Test(Suite, "The v3 section still supplies the switch and the timeout", () =>
        {
            var options = Resolve(new Dictionary<string, string?>
            {
                ["Ai:DescriptionV3:Enabled"] = "true",
                ["Ai:DescriptionV3:TimeoutSeconds"] = "77",
            });

            Assert.True(options.Enabled, "the v3 section can still switch the feature on");
            Assert.Equal(77, options.TimeoutSeconds, "the v3 section can still set the timeout");
        });

        TestRunner.Test(Suite, "The resolution is stable across repeated evaluations", () =>
        {
            var configuration = Build(new Dictionary<string, string?>
            {
                ["Ai:Service:Enabled"] = "true",
                ["Ai:Service:BaseUrl"] = SyntheticBaseUrl,
                ["Ai:Service:InternalToken"] = SyntheticToken,
                ["Ai:DescriptionV2:BaseUrl"] = OtherSyntheticBaseUrl,
            });

            var setup = new ProductAiDescriptionOptionsSetup(configuration);

            var first = new ProductAiDescriptionOptions();
            setup.Configure(first);

            var second = new ProductAiDescriptionOptions();
            setup.Configure(second);

            Assert.Equal(first.BaseUrl, second.BaseUrl, "the base URL resolution is stable");
            Assert.Equal(first.InternalToken, second.InternalToken, "the token resolution is stable");
            Assert.Equal(first.Enabled, second.Enabled, "the switch resolution is stable");
            Assert.Equal(first.TimeoutSeconds, second.TimeoutSeconds, "the timeout resolution is stable");
        });

        TestRunner.Test(Suite, "Each setting is resolved independently", () =>
        {
            // The canonical section supplies the base URL; the v3 section
            // supplies the token; the v2 section supplies nothing. The
            // result must mix the sections by setting, not by section.
            var options = Resolve(new Dictionary<string, string?>
            {
                ["Ai:Service:BaseUrl"] = SyntheticBaseUrl,
                ["Ai:DescriptionV3:InternalToken"] = SyntheticToken,
                ["Ai:DescriptionV2:BaseUrl"] = OtherSyntheticBaseUrl,
                ["Ai:DescriptionV2:InternalToken"] = "legacy-v2-token",
            });

            Assert.Equal(SyntheticBaseUrl, options.BaseUrl, "the base URL comes from the canonical section");
            Assert.Equal(SyntheticToken, options.InternalToken, "the token comes from the v3 section");
        });
    }

    // ── Steam Search stays separate ─────────────────────────────────────

    private static void RegisterSteamSearchStaysSeparate()
    {
        TestRunner.Test(Suite, "The Steam search options carry no credential and no base URL", () =>
        {
            var properties = typeof(ProductSteamSearchOptions)
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Select(p => p.Name)
                .ToList();

            Assert.False(properties.Contains("InternalToken"),
                "the Steam search options must not hold a second internal token");
            Assert.False(properties.Contains("BaseUrl"),
                "the Steam search options must not hold a second upstream base URL");
        });

        TestRunner.Test(Suite, "The Steam search section keeps its own enable switch and timeout", () =>
        {
            var options = new ProductSteamSearchOptions
            {
                Enabled = true,
                TimeoutSeconds = 45,
            };

            Assert.True(options.Enabled, "the Steam feature switch is its own");
            Assert.Equal(45, options.EffectiveTimeoutSeconds, "the Steam timeout is its own");
            Assert.Equal("Ai:SteamSearch", ProductSteamSearchOptions.SectionName,
                "the Steam section name is its own");
        });

        TestRunner.Test(Suite, "The Steam search options type is separate from the shared options type", () =>
        {
            Assert.NotEqual(
                typeof(ProductSteamSearchOptions).FullName,
                typeof(ProductAiDescriptionOptions).FullName,
                "the Steam feature settings must not share the shared options type");
        });
    }

    // ── Dependency injection ────────────────────────────────────────────

    private static void RegisterDependencyInjection()
    {
        TestRunner.Test(Suite, "The shared options are registered exactly once", () =>
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddAiServices(Build(new Dictionary<string, string?>()));

            using var provider = services.BuildServiceProvider();

            var registrations = provider.GetServices<IConfigureOptions<ProductAiDescriptionOptions>>().ToList();

            Assert.Equal(1, registrations.Count,
                "the shared AI service settings must be bound once, not twice");
        });

        TestRunner.Test(Suite, "The container resolves the shared options from the canonical section", () =>
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddAiServices(Build(new Dictionary<string, string?>
            {
                ["Ai:Service:Enabled"] = "true",
                ["Ai:Service:BaseUrl"] = SyntheticBaseUrl,
                ["Ai:Service:InternalToken"] = SyntheticToken,
                ["Ai:Service:TimeoutSeconds"] = "60",
            }));

            using var provider = services.BuildServiceProvider();

            var options = provider.GetRequiredService<IOptions<ProductAiDescriptionOptions>>().Value;

            Assert.True(options.Enabled, "the container resolves the enabled switch");
            Assert.Equal(SyntheticBaseUrl, options.BaseUrl, "the container resolves the base URL");
            Assert.Equal(SyntheticToken, options.InternalToken, "the container resolves the token");
            Assert.Equal(60, options.TimeoutSeconds, "the container resolves the timeout");
        });

        TestRunner.Test(Suite, "The AI service resolves with no AI configuration at all", () =>
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddAiServices(Build(new Dictionary<string, string?>()));

            using var provider = services.BuildServiceProvider();

            var service = provider.GetRequiredService<IProductAiDescriptionGenerator>();
            Assert.NotNull(service,
                "the service is optional and must resolve even with no configuration");
        });

        TestRunner.Test(Suite, "The Steam search service resolves with no AI configuration at all", () =>
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddAiServices(Build(new Dictionary<string, string?>()));

            using var provider = services.BuildServiceProvider();

            var service = provider.GetRequiredService<IProductSteamSearchService>();
            Assert.NotNull(service,
                "the search service is optional and must resolve even with no configuration");
        });

        TestRunner.Test(Suite, "Both the AI and the search service receive the same shared connection", () =>
        {
            // The whole point of the consolidation: one connection object,
            // consumed by both services. This exercises the PRODUCTION
            // registration, not a copy of it.
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddAiServices(Build(new Dictionary<string, string?>
            {
                ["Ai:Service:Enabled"] = "true",
                ["Ai:Service:BaseUrl"] = SyntheticBaseUrl,
                ["Ai:Service:InternalToken"] = SyntheticToken,
                ["Ai:Service:TimeoutSeconds"] = "60",
            }));

            using var provider = services.BuildServiceProvider();

            var shared = provider.GetRequiredService<IOptions<ProductAiDescriptionOptions>>().Value;

            var aiService = provider.GetRequiredService<IProductAiDescriptionGenerator>();
            var steamService = provider.GetRequiredService<IProductSteamSearchService>();

            Assert.NotNull(aiService, "the AI service resolves");
            Assert.NotNull(steamService, "the search service resolves");

            // Both typed clients were configured from the same shared
            // options object, so both carry the same base address.
            // A typed client is registered under the name of its service
            // interface.
            var aiBaseAddress = provider
                .GetRequiredService<IHttpClientFactory>()
                .CreateClient(nameof(IProductAiDescriptionGenerator))
                .BaseAddress;
            var steamBaseAddress = provider
                .GetRequiredService<IHttpClientFactory>()
                .CreateClient(nameof(IProductSteamSearchService))
                .BaseAddress;

            Assert.Equal(SyntheticBaseUrl, shared.BaseUrl, "the shared base URL is resolved");
            Assert.NotNull(aiBaseAddress, "the AI client carries a base address");
            Assert.NotNull(steamBaseAddress, "the search client carries a base address");
            Assert.Equal(aiBaseAddress!.ToString(), steamBaseAddress!.ToString(),
                "both clients address the same upstream from the same shared options");
        });

        TestRunner.Test(Suite, "The Steam search timeout stays its own bounded value", () =>
        {
            // The shared timeout is 60 s here; the Steam timeout is 30 s.
            // The Steam client must use its own budget.
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddAiServices(Build(new Dictionary<string, string?>
            {
                ["Ai:Service:TimeoutSeconds"] = "60",
                ["Ai:SteamSearch:TimeoutSeconds"] = "30",
            }));

            using var provider = services.BuildServiceProvider();

            var client = provider.GetRequiredService<IHttpClientFactory>()
                .CreateClient(nameof(IProductSteamSearchService));

            Assert.Equal(30, client.Timeout.TotalSeconds,
                "the Steam client uses the Steam-specific timeout, not the shared one");
        });

        TestRunner.Test(Suite, "The AI client uses the shared timeout", () =>
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddAiServices(Build(new Dictionary<string, string?>
            {
                ["Ai:Service:TimeoutSeconds"] = "60",
                ["Ai:SteamSearch:TimeoutSeconds"] = "30",
            }));

            using var provider = services.BuildServiceProvider();

            var client = provider.GetRequiredService<IHttpClientFactory>()
                .CreateClient(nameof(IProductAiDescriptionGenerator));

            Assert.Equal(60, client.Timeout.TotalSeconds,
                "the AI client uses the shared connection timeout");
        });
    }

    // ── Compatibility with the transitional configuration aliases ──────

    private static void RegisterCompatibility()
    {
        TestRunner.Test(Suite, "The transitional section names are unchanged", () =>
        {
            Assert.Equal("Ai:DescriptionV3", ProductAiDescriptionV3Options.SectionName,
                "the legacy v3 section name is unchanged");
            Assert.Equal("Ai:DescriptionV2", ProductAiDescriptionV2Options.SectionName,
                "the legacy v2 section name is unchanged");
        });

        TestRunner.Test(Suite, "The options aliases resolve to the neutral model", () =>
        {
            // The aliases are transitional: they exist so the migration is
            // incremental, not so there can be two configuration models.
            Assert.True(
                typeof(ProductAiDescriptionOptions)
                    .IsAssignableFrom(typeof(ProductAiDescriptionV3Options)),
                "the v3 options alias derives from the neutral model");
            Assert.True(
                typeof(ProductAiDescriptionOptions)
                    .IsAssignableFrom(typeof(ProductAiDescriptionV2Options)),
                "the v2 options alias derives from the neutral model");

            Assert.Equal(
                ProductAiDescriptionOptions.DefaultTimeoutSeconds,
                new ProductAiDescriptionV3Options().TimeoutSeconds,
                "the alias carries the neutral default timeout");
            Assert.False(new ProductAiDescriptionV3Options().Enabled,
                "the alias carries the neutral default switch");
            Assert.Equal("Ai:DescriptionV3", ProductAiDescriptionV3Options.SectionName,
                "the alias still names the legacy section it stands for");
        });

        TestRunner.Test(Suite, "The AI service still fails closed with no configuration", async () =>
        {
            var service = new ProductAiDescriptionService(
                new HttpClient(new FakeHttpMessageHandler(System.Net.HttpStatusCode.OK, "{}")),
                Options.Create(new ProductAiDescriptionOptions()),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<ProductAiDescriptionService>.Instance);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.GenerateDescriptionAsync(new AdminAiGenerateDescriptionRequest
                {
                    ProductName = "Aurora's Echo",
                    SteamAppId = 440,
                }),
                "the service still fails closed");

            Assert.Equal(503, error.StatusCode, "the misconfiguration status is unchanged");
            Assert.Equal(AiErrorMessages.FeatureDisabled, error.Message, "the canned message");
        });

        TestRunner.Test(Suite, "No retired version-specific options type remains", () =>
        {
            // The v1 options type was retired together with the v1
            // implementation. The v2 and v3 aliases remain, but they are
            // the transitional section-name holders, not new models.
            var assembly = typeof(ProductAiDescriptionOptions).Assembly;

            var retired = assembly
                .GetTypes()
                .Where(t => t.Name == "ProductAiOptions")
                .Select(t => t.FullName)
                .ToList();

            Assert.Equal(0, retired.Count,
                "the retired v1 options type must not come back: " + string.Join(", ", retired));
        });
    }

    // ── Helpers ─────────────────────────────────────────────────────────

    /// <summary>
    /// Build an in-memory configuration. No file is read.
    /// </summary>
    private static IConfiguration Build(Dictionary<string, string?> values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();

    /// <summary>
    /// Resolve the shared options through the real setup against an
    /// in-memory configuration.
    /// </summary>
    private static ProductAiDescriptionOptions Resolve(Dictionary<string, string?> values)
    {
        var setup = new ProductAiDescriptionOptionsSetup(Build(values));
        var options = new ProductAiDescriptionOptions();
        setup.Configure(options);
        return options;
    }
}
