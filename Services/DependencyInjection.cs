using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Services.DTOs;
using Services.Implementations;
using Services.Interfaces;

namespace Services;

public static class DependencyInjection
{
    public static IServiceCollection AddServs(this IServiceCollection services)
    {
        services.AddScoped<IAuthService, AuthService>();
        services.AddScoped<IJwtTokenService, JwtTokenService>();
        services.AddScoped<IRefreshTokenService, RefreshTokenService>();
        services.AddScoped<IProductCatalogService, ProductCatalogService>();
        services.AddScoped<IReviewService, ReviewService>();
        services.AddScoped<IWishlistService, WishlistService>();
        services.AddScoped<ICartService, CartService>();
        services.AddScoped<IOrderService, OrderService>();
        services.AddScoped<IAdminProductService, AdminProductService>();
        services.AddScoped<IAdminUserService, AdminUserService>();
        services.AddScoped<IAdminCategoryService, AdminCategoryService>();
        services.AddScoped<IAdminTagService, AdminTagService>();
        services.AddScoped<IAdminPublisherService, AdminPublisherService>();
        services.AddScoped<IAdminDeveloperService, AdminDeveloperService>();
        services.AddScoped<IAdminRoleService, AdminRoleService>();
        services.AddScoped<IAdminDiscountService, AdminDiscountService>();
        services.AddScoped<IAdminDashboardService, AdminDashboardService>();
        services.AddScoped<ICheckoutService, CheckoutService>();
        services.AddScoped<ISteamKeyService, SteamKeyService>();
        services.AddScoped<IImageUploadService, CloudinaryImageUploadService>();
        services.AddScoped<ICurrentUserService, CurrentUserService>();
        services.AddScoped<IAiGenerationJobService, AiGenerationJobService>();

        // The read-only startup probe for the AI generation job table's
        // schema prerequisite, and the validator that turns the probe's
        // answer into a startup decision. Both are scoped, because the
        // probe depends on the scoped DbContext, and they are resolved
        // inside a scope the startup gate opens for itself.
        services.AddScoped<IAiGenerationJobSchemaProbe, AiGenerationJobSchemaProbe>();
        services.AddScoped<IAiGenerationJobSchemaValidator, AiGenerationJobSchemaValidator>();

        // The liveness and readiness health checks. The readiness probe is
        // scoped, because it depends on the scoped DbContext; the
        // readiness service is scoped alongside it.
        services.AddScoped<IDatabaseConnectivityProbe, DatabaseConnectivityProbe>();
        services.AddScoped<IDatabaseReadinessService, DatabaseReadinessService>();
        return services;
    }

    /// <summary>
    /// Register the configuration for the liveness and readiness health
    /// checks.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The application configuration.</param>
    /// <returns>The service collection, for chaining.</returns>
    /// <remarks>
    /// The section is <c>Health</c>. It carries the readiness check's
    /// bounded timeout and no credential.
    /// </remarks>
    public static IServiceCollection AddHealthCheckOptions(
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

        services.Configure<HealthCheckOptions>(
            configuration.GetSection(HealthCheckOptions.SectionName));

        return services;
    }

    public static IServiceCollection AddAuthOptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<AuthTokenOptions>(configuration.GetSection(AuthTokenOptions.SectionName));
        services.Configure<JwtTokenOptions>(configuration.GetSection(JwtTokenOptions.SectionName));
        services.Configure<FrontendOptions>(configuration.GetSection(FrontendOptions.SectionName));
        return services;
    }

    /// <summary>
    /// Register the configuration for the asynchronous AI
    /// description-generation job subsystem.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The application configuration.</param>
    /// <returns>The service collection, for chaining.</returns>
    /// <remarks>
    /// <para>
    /// The job section is bound once, from <c>Ai:Job</c> — the singular
    /// section name, matching the existing <c>Ai:Service</c> and
    /// <c>Ai:SteamSearch</c> sections. There is no transitional
    /// <c>Ai:Jobs</c> alias and no second configuration hierarchy for this
    /// feature.
    /// </para>
    /// <para>
    /// The shared master switch is folded into the job options by
    /// <see cref="AiGenerationJobOptionsSetup"/>, which reads the resolved
    /// <see cref="ProductAiDescriptionOptions"/>. The effective switch is
    /// therefore a conjunction of the two, and it exists in exactly one
    /// place: <see cref="AiGenerationJobOptions.EffectiveJobEnabled"/>.
    /// </para>
    /// <para>
    /// This registration does <b>not</b> register the worker or the cleanup
    /// service. Those are hosted services and belong to a later stage.
    /// </para>
    /// </remarks>
    public static IServiceCollection AddAiJobOptions(this IServiceCollection services, IConfiguration configuration)
    {
        if (services is null)
        {
            throw new ArgumentNullException(nameof(services));
        }

        if (configuration is null)
        {
            throw new ArgumentNullException(nameof(configuration));
        }

        services.Configure<AiGenerationJobOptions>(
            configuration.GetSection(AiGenerationJobOptions.SectionName));

        // The master switch is resolved from the SHARED options object, not
        // from the configuration a second time, so the job subsystem sees the
        // same effective master switch the AI endpoints see — including the
        // deterministic legacy-section fallback that
        // ProductAiDescriptionOptionsSetup applies.
        //
        // The factory form defers the resolution to container-build time, so
        // no second service provider is created and the ordering of this
        // registration relative to AddAiServices does not matter.
        services.AddSingleton<IConfigureOptions<AiGenerationJobOptions>>(
            sp => new AiGenerationJobOptionsSetup(
                sp.GetRequiredService<IOptions<ProductAiDescriptionOptions>>()));

        return services;
    }
}
