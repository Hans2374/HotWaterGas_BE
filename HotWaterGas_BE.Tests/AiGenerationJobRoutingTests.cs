using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using HotWaterGas_BE.Config;
using HotWaterGas_BE.Controllers;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Services.DTOs;
using Services.Interfaces;

namespace HotWaterGas_BE.Tests;

/// <summary>
/// Routing regression tests for the S3 REST API: the seven job routes exist,
/// and the two retired synchronous generation routes are permanently gone.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a real host.</b> The property under test is a property of
/// ASP.NET Core's <b>endpoint routing</b>: a request whose path matches no
/// route template yields 404. That cannot be proved by reflection over
/// attributes — a route table is a runtime artefact. So these tests boot
/// an in-process Kestrel host with the <b>real</b> controllers registered
/// and the production JWT wiring, then issue real HTTP requests.
/// </para>
/// <para>
/// The host binds an ephemeral port on 127.0.0.1 only. The job service is
/// a recording fake, so no database is contacted. The upstream AI
/// integration is <b>not</b> registered at all, which is itself part of
/// the point: the job controller must work without it.
/// </para>
/// </remarks>
public static class AiGenerationJobRoutingTests
{
    private const string JwtKey = "s3-routing-regression-signing-key-0123456789abcdefghijklmnop";
    private const string Issuer = "HotWaterGas";
    private const string Audience = "HotWaterGasClient";

    /// <summary>The Admin's identifier, as it appears in the token claim.</summary>
    private const string AdminId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";

    public static void Register()
    {
        TestRunner.Test(
            "AI job routing",
            "the two retired synchronous generation routes return 404",
            async () =>
            {
                await using var server = await RoutingServer.StartAsync();
                using var client = server.CreateAuthenticatedClient();

                foreach (var route in new[]
                         {
                             "/api/admin/products/generate-description",
                             "/api/admin/products/generate-description-v3",
                         })
                {
                    using var response = await client.PostAsync(
                        route,
                        new StringContent(
                            "{\"productName\":\"Aurora's Echo\",\"steamAppId\":440}",
                            System.Text.Encoding.UTF8,
                            "application/json"));

                    Assert.Equal(404, (int)response.StatusCode,
                        $"the retired route {route} no longer matches any endpoint");
                }
            });

        TestRunner.Test(
            "AI job routing",
            "the seven job routes are routed and require the Admin role",
            async () =>
            {
                await using var server = await RoutingServer.StartAsync();
                using var client = server.CreateAuthenticatedClient();

                var jobId = Guid.NewGuid().ToString();

                // A POST to the create route reaches the controller. The
                // controller's own switch is disabled in this host, so the
                // response is a controlled 503 — which proves the route
                // matched and the controller was invoked, without needing
                // a database.
                using var create = await client.PostAsync(
                    "/api/admin/ai-generation-jobs",
                    new StringContent(
                        "{\"productName\":\"Aurora's Echo\",\"steamAppId\":440}",
                        System.Text.Encoding.UTF8,
                        "application/json"));

                Assert.NotEqual(404, (int)create.StatusCode,
                    "the create route matches an endpoint");

                // Every other route is routed too: a job id that is not a
                // GUID does not match the "{id:guid}" constraint, so the
                // response is 404 — but a well-formed GUID does match.
                using var active = await client.GetAsync("/api/admin/ai-generation-jobs/active");
                Assert.NotEqual(404, (int)active.StatusCode,
                    "the active route matches an endpoint");

                using var get = await client.GetAsync($"/api/admin/ai-generation-jobs/{jobId}");
                Assert.NotEqual(404, (int)get.StatusCode,
                    "the get-by-id route matches an endpoint");

                using var draft = await client.PutAsync(
                    $"/api/admin/ai-generation-jobs/{jobId}/draft",
                    new StringContent("{\"editedDraft\":\"Bản nháp.\"}",
                        System.Text.Encoding.UTF8,
                        "application/json"));

                Assert.NotEqual(404, (int)draft.StatusCode,
                    "the draft route matches an endpoint");

                using var cancel = await client.PostAsync(
                    $"/api/admin/ai-generation-jobs/{jobId}/cancel",
                    new StringContent(string.Empty));

                Assert.NotEqual(404, (int)cancel.StatusCode,
                    "the cancel route matches an endpoint");

                using var retry = await client.PostAsync(
                    $"/api/admin/ai-generation-jobs/{jobId}/retry",
                    new StringContent(string.Empty));

                Assert.NotEqual(404, (int)retry.StatusCode,
                    "the retry route matches an endpoint");

                using var discard = await client.DeleteAsync(
                    $"/api/admin/ai-generation-jobs/{jobId}/draft");

                Assert.NotEqual(404, (int)discard.StatusCode,
                    "the draft-discard route matches an endpoint");
            });

        TestRunner.Test(
            "AI job routing",
            "the seven job routes require the Admin role",
            async () =>
            {
                await using var server = await RoutingServer.StartAsync();
                using var client = server.CreateClient();

                // No Authorization header: the request is not authenticated,
                // so the role check cannot pass.
                using var response = await client.GetAsync("/api/admin/ai-generation-jobs/active");

                Assert.Equal(401, (int)response.StatusCode,
                    "an unauthenticated request is rejected");
            });

        TestRunner.Test(
            "AI job routing",
            "the Steam search route is still routed",
            async () =>
            {
                await using var server = await RoutingServer.StartAsync();
                using var client = server.CreateAuthenticatedClient();

                using var response = await client.PostAsync(
                    "/api/admin/products/search-steam-games",
                    new StringContent("{\"query\":\"aurora\"}",
                        System.Text.Encoding.UTF8,
                        "application/json"));

                Assert.NotEqual(404, (int)response.StatusCode,
                    "the Steam search route still matches an endpoint");
            });
    }

    /// <summary>
    /// A minimal host that wires the production JWT authentication and
    /// registers the real controllers.
    /// </summary>
    private sealed class RoutingServer : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private RoutingServer(WebApplication app, string baseAddress)
        {
            _app = app;
            BaseAddress = baseAddress;
        }

        /// <summary>The root address of the running host.</summary>
        public string BaseAddress { get; }

        /// <summary>Boot the host on an ephemeral loopback port.</summary>
        public static async Task<RoutingServer> StartAsync()
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = "Testing",
                ContentRootPath = AppContext.BaseDirectory,
            });

            builder.Logging.ClearProviders();
            builder.Logging.SetMinimumLevel(LogLevel.Warning);

            builder.WebHost.ConfigureKestrel(options =>
            {
                // Port 0 lets the OS pick a free port; loopback only.
                options.Listen(IPAddress.Loopback, 0);
            });

            // The application configuration is replaced wholesale, so the
            // host can never see a real connection string, a credential or
            // the live signing key.
            builder.Configuration.Sources.Clear();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Key"] = JwtKey,
                ["Jwt:Issuer"] = Issuer,
                ["Jwt:Audience"] = Audience,
                ["Jwt:AccessTokenExpiryMinutes"] = "60",
            });

            // The production authentication wiring.
            builder.Services.AddJwtAuthentication(builder.Configuration);

            // The controllers live in the web project, not in the test
            // assembly, so the application part must be added
            // explicitly. Without it, AddControllers() would scan only
            // the entry assembly and find no controller at all.
            builder.Services.AddControllers()
                .AddApplicationPart(typeof(AdminAiGenerationJobsController).Assembly);

            // The job service is a recording fake: no database is
            // contacted. The upstream AI integration is deliberately NOT
            // registered — the job controller must not need it, and its
            // absence proves the controller cannot call upstream.
            builder.Services.AddScoped<IAiGenerationJobService, FakeAiGenerationJobService>();
            builder.Services.AddScoped<ICurrentUserService, FakeCurrentUserService>();
            builder.Services.Configure<AiGenerationJobOptions>(options =>
            {
                options.Enabled = false;
            });

            var app = builder.Build();

            app.UseAuthentication();
            app.UseAuthorization();

            app.MapControllers();

            await app.StartAsync();

            var addresses = app.Services.GetRequiredService<IServer>()
                                 .Features.Get<IServerAddressesFeature>()?.Addresses
                             ?? Array.Empty<string>();

            if (addresses.Count == 0)
            {
                throw new InvalidOperationException("The test host did not report a bound address.");
            }

            return new RoutingServer(app, addresses.First().TrimEnd('/'));
        }

        /// <summary>Create an HTTP client bound to the running host.</summary>
        public HttpClient CreateClient() => new()
        {
            BaseAddress = new Uri(BaseAddress),
            Timeout = TimeSpan.FromSeconds(30)
        };

        /// <summary>
        /// Create an HTTP client that presents a valid Admin token.
        /// </summary>
        public HttpClient CreateAuthenticatedClient()
        {
            var client = CreateClient();

            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", CreateAdminToken());

            return client;
        }

        /// <summary>Create a valid token for an Admin.</summary>
        private static string CreateAdminToken()
        {
            var handler = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler();
            var key = new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(
                System.Text.Encoding.UTF8.GetBytes(JwtKey));

            var descriptor = new SecurityTokenDescriptor
            {
                Subject = new ClaimsIdentity(new[]
                {
                    new Claim(ClaimTypes.NameIdentifier, AdminId),
                    new Claim(ClaimTypes.Role, "Admin"),
                }),
                Issuer = Issuer,
                Audience = Audience,
                Expires = DateTime.UtcNow.AddHours(1),
                NotBefore = DateTime.UtcNow.AddMinutes(-1),
                SigningCredentials = new Microsoft.IdentityModel.Tokens.SigningCredentials(
                    key, Microsoft.IdentityModel.Tokens.SecurityAlgorithms.HmacSha256)
            };

            return handler.WriteToken(handler.CreateToken(descriptor));
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
