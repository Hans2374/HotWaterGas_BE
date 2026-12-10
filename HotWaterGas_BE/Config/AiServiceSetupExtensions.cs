using Microsoft.Extensions.Options;
using Services.DTOs;
using Services.Implementations;
using Services.Interfaces;

namespace HotWaterGas_BE.Config;

/// <summary>
/// The dependency-injection registrations for the HotWaterGas_AI Python
/// service integrations.
/// </summary>
/// <remarks>
/// <para>
/// These registrations used to live inline in <c>Program.cs</c>. They are
/// consolidated here for one reason: the shared AI service connection must
/// be bound <b>exactly once</b>, and that guarantee is only meaningful if
/// the binding and everything that consumes it live in the same place.
/// A second registration elsewhere could silently reintroduce the
/// duplicate-binding problem this step removes.
/// </para>
/// <para>
/// <b>The shape of the configuration.</b> There is one neutral options
/// model, <see cref="ProductAiDescriptionOptions"/>, bound to the
/// canonical <c>Ai:Service</c> section. The AI description generation
/// and the Steam Store Search both talk to the same Python service,
/// so they share that one binding for the base URL and the internal
/// token. The Steam Search keeps its own
/// <see cref="ProductSteamSearchOptions"/> for its feature switch and its
/// own bounded timeout, because those are properties of that feature.
/// </para>
/// <para>
/// <b>The legacy sections are still read.</b> The transitional
/// <c>Ai:DescriptionV3</c> and <c>Ai:DescriptionV2</c> sections are
/// consulted as fallbacks, so a deployment that has not migrated yet
/// keeps working unchanged. They are read in exactly one place —
/// <see cref="ProductAiDescriptionOptionsSetup"/> — and can be removed
/// once every deployment has been migrated and verified.
/// </para>
/// </remarks>
public static class AiServiceSetupExtensions
{
    /// <summary>
    /// Register the AI description generation and Steam Store Search
    /// integrations.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The application configuration.</param>
    /// <returns>The service collection, for chaining.</returns>
    public static IServiceCollection AddAiServices(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        if (services is null)
        {
            throw new ArgumentNullException(nameof(services));
        }

        if (configuration is null)
        {
            throw new ArgumentNullException(nameof(configuration));
        }

        // ── The shared AI service connection ────────────────────────────
        // ONE binding, ONE options type, ONE source of truth for the
        // base URL and the internal token.
        //
        // The resolution is deterministic and per setting, and it is
        // implemented in exactly one place: ProductAiDescriptionOptionsSetup.
        // The canonical "Ai:Service" section wins; the transitional
        // "Ai:DescriptionV3" and "Ai:DescriptionV2" sections are consulted
        // as fallbacks so an unmigrated deployment keeps working.
        services.AddOptions();
        services.AddSingleton<IConfigureOptions<ProductAiDescriptionOptions>>(
            new ProductAiDescriptionOptionsSetup(configuration));

        // ── The AI description generation ────────────────────────────
        // The current implementation. It reads the SHARED connection from
        // the canonical "Ai:Service" binding above.
        services.AddHttpClient<IProductAiDescriptionGenerator, ProductAiDescriptionService>(
            (serviceProvider, httpClient) =>
            {
                var options = serviceProvider
                    .GetRequiredService<IOptions<ProductAiDescriptionOptions>>()
                    .Value;

                // Apply configuration only when present and parseable. Never call
                // new Uri(...) on an empty or invalid BaseUrl: the service
                // reports a misconfiguration as a controlled HTTP 503 when a
                // request is made.
                if (!string.IsNullOrWhiteSpace(options.BaseUrl)
                    && Uri.TryCreate(options.BaseUrl.Trim(), UriKind.Absolute, out var baseUri))
                {
                    httpClient.BaseAddress = baseUri;
                }

                // The path translates a long store description against a
                // local Ollama server on CPU, which routinely takes well over a
                // minute. The effective timeout is validated and bounded by the
                // options object, so it is never zero, negative, or unbounded.
                httpClient.Timeout = TimeSpan.FromSeconds(options.EffectiveTimeoutSeconds);
            });

        // ── Steam Store Search ─────────────────────────────────────────
        // The Steam-specific settings stay separate: the .NET-side enable
        // switch and the bounded timeout for a fast, single lookup. The
        // upstream base URL and the shared internal token come from the
        // canonical "Ai:Service" binding, because the Steam search and the
        // AI description generation talk to the SAME Python service and
        // therefore share ONE credential. Duplicating the token would create
        // a second place to rotate it and a second place to leak it.
        //
        // The Steam feature switch itself lives in the Python service
        // (steam_retrieval_enabled). This switch only governs whether the
        // .NET side is willing to make the call; it cannot and does not
        // enable the feature upstream.
        services.Configure<ProductSteamSearchOptions>(
            configuration.GetSection(ProductSteamSearchOptions.SectionName));

        services.AddHttpClient<IProductSteamSearchService, ProductSteamSearchService>(
            (serviceProvider, httpClient) =>
            {
                var options = serviceProvider
                    .GetRequiredService<IOptions<ProductSteamSearchOptions>>()
                    .Value;

                var upstreamOptions = serviceProvider
                    .GetRequiredService<IOptions<ProductAiDescriptionOptions>>()
                    .Value;

                // Apply configuration only when present and parseable. Never call
                // new Uri(...) on an empty or invalid BaseUrl: the service
                // reports a misconfiguration as a controlled HTTP 503 when a
                // request is made.
                if (!string.IsNullOrWhiteSpace(upstreamOptions.BaseUrl)
                    && Uri.TryCreate(upstreamOptions.BaseUrl.Trim(), UriKind.Absolute, out var baseUri))
                {
                    httpClient.BaseAddress = baseUri;
                }

                // A Steam search is a fast, bounded lookup against a public
                // storefront. The effective timeout is validated and bounded by
                // the Steam options object, so it is never zero, negative, or
                // unbounded.
                httpClient.Timeout = TimeSpan.FromSeconds(options.EffectiveTimeoutSeconds);
            });

        return services;
    }
}
