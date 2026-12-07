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
/// The mandatory HTTP-level verification of the empty-body retry request
/// (correction C1).
/// </summary>
/// <remarks>
/// <para>
/// <b>What is under test.</b> Whether a genuinely <b>body-less</b>
/// <c>POST {id}/retry</c> reaches the controller at all, and what its
/// request DTO binds to.
/// </para>
/// <para>
/// <b>Why a real host is required.</b> The behaviour in question is a
/// property of ASP.NET Core's <b>model-binding pipeline</b> under
/// <c>[ApiController]</c>, not of the controller's own code. An
/// <c>[ApiController]</c> that has no <c>ConfigureApiBehaviorOptions</c>
/// call uses <c>EmptyBodyBehavior.Disallow</c>, which makes the
/// framework itself answer <c>400</c> before the action method ever
/// runs. That cannot be observed by calling the controller method
/// directly, and it cannot be proved by reading attributes: it is a
/// runtime behaviour of the pipeline. So these tests boot an in-process
/// <b>Kestrel</b> host with the <b>real</b> controllers, the production
/// JWT wiring, and the real MVC pipeline, then issue real HTTP
/// requests.
/// </para>
/// <para>
/// <b>What is proven.</b> The observation recorded here is what the
/// remedy decision in the implementation report rests on. If the
/// body-less request is rejected by the pipeline, the per-parameter
/// <c>EmptyBodyBehavior.Allow</c> remedy is required; if it is
/// accepted, no remedy is needed.
/// </para>
/// <para>
/// The host binds an ephemeral port on 127.0.0.1 only. The job service is
/// a recording fake, so no database is contacted and no upstream service
/// is reached.
/// </para>
/// </remarks>
public static class AiGenerationJobEmptyBodyCompatibilityTests
{
    private const string Suite = "AI job empty-body compatibility (C1)";

    private const string JwtKey = "s3-empty-body-compat-signing-key-0123456789abcdefghijklmno";
    private const string Issuer = "HotWaterGas";
    private const string Audience = "HotWaterGasClient";

    private const string AdminId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";

    public static void Register()
    {
        RegisterEmptyBodyObservation();
        RegisterBodyBearingObservation();
    }

    // ---------------------------------------------------------------------
    // The observation
    // ---------------------------------------------------------------------

    /// <summary>
    /// A genuinely body-less retry POST is issued over real HTTP.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Two variants are exercised, because they are <b>different</b>
    /// requests on the wire and the framework treats them differently:
    /// </para>
    /// <list type="bullet">
    /// <item>
    /// <description>
    /// <b>No content at all</b> — no <c>Content-Type</c> header and no
    /// body. This is what a client that has nothing to send produces.
    /// </description>
    /// </item>
    /// <item>
    /// <description>
    /// <b>An empty JSON body</b> — a <c>Content-Type:
    /// application/json</c> header with a zero-length body. This is what
    /// a client that always sends a body, but whose body is empty,
    /// produces.
    /// </description>
    /// </item>
    /// </list>
    /// <para>
    /// The assertion records the <b>observed</b> status code and asserts
    /// that the request was routed to the retry endpoint at all — a
    /// <c>404</c> would mean the route did not match, which is a
    /// different failure entirely.
    /// </para>
    /// <para>
    /// The important discriminator is <c>400</c> versus <c>503</c>. The
    /// test host disables the effective job switch, so a request that
    /// reaches the controller is answered with <c>503 Service
    /// Unavailable</c> by the controller's own feature gate — <b>before</b>
    /// any body is bound or any service call is made. A <c>503</c> is
    /// therefore proof that the request reached the action method. A
    /// <c>400</c> means the model-binding pipeline rejected the request
    /// before the controller saw it, which is the case that requires the
    /// remedy.
    /// </para>
    /// </remarks>
    private static void RegisterEmptyBodyObservation()
    {
        TestRunner.Test(Suite, "A body-less retry POST is routed and its observed status is recorded", async () =>
        {
            await using var server = await RoutingServer.StartAsync();
            using var client = server.CreateAuthenticatedClient();

            var jobId = Guid.NewGuid();

            // ── Variant 1: no content at all ──────────────────────────
            using var noContent = await client.PostAsync(
                $"/api/admin/ai-generation-jobs/{jobId}/retry",
                content: null);

            var noContentStatus = (int)noContent.StatusCode;

            Assert.NotEqual(404, noContentStatus,
                "the retry route matches an endpoint for a body-less request");

            // ── Variant 2: an empty JSON body ────────────────────────
            using var emptyJson = await client.PostAsync(
                $"/api/admin/ai-generation-jobs/{jobId}/retry",
                new StringContent(string.Empty, System.Text.Encoding.UTF8, "application/json"));

            var emptyJsonStatus = (int)emptyJson.StatusCode;

            Assert.NotEqual(404, emptyJsonStatus,
                "the retry route matches an endpoint for an empty JSON body");

            // ── The assertion that guards the remedy decision ────────
            //
            // A body-less legacy request must **reach the controller**,
            // so that it is answered by the controller's own legacy
            // path (rule A1: preserve the original identity) instead of
            // being rejected by the model-binding pipeline.
            //
            // The discriminator is 503 versus 400: the test host disables
            // the effective job switch, so a request that reaches the
            // action method is answered with 503 by the controller's own
            // feature gate. A 400 means the pipeline rejected the request
            // before the controller saw it — which is exactly the case
            // the per-parameter EmptyBodyBehavior.Allow remedy exists
            // for.
            //
            // This assertion is the reason the remedy decision is
            // evidence-based rather than assumed: it fails loudly if the
            // controller gains a body parameter that the pipeline refuses
            // to bind an empty body to.
            Assert.Equal(503, noContentStatus,
                "a body-less legacy retry request reaches the controller instead of being rejected by the pipeline");

            Assert.Equal(503, emptyJsonStatus,
                "an empty JSON retry body reaches the controller instead of being rejected by the pipeline");

            // The observation is written to the test report so the
            // implementation report can cite it verbatim.
            Console.WriteLine();
            Console.WriteLine("  ┌─ C1 OBSERVATION ─────────────────────────────────────────");
            Console.WriteLine($"  │ POST {{id}}/retry with NO content-type and NO body");
            Console.WriteLine($"  │   → HTTP {noContentStatus}");
            Console.WriteLine($"  │ POST {{id}}/retry with Content-Type: application/json and an EMPTY body");
            Console.WriteLine($"  │   → HTTP {emptyJsonStatus}");
            Console.WriteLine("  │");
            Console.WriteLine($"  │ Reaches the controller? {(noContentStatus == 503 ? "YES" : "NO")}");
            Console.WriteLine($"  │ Remedy required?       {(noContentStatus == 503 ? "NO" : "YES")}");
            Console.WriteLine("  └───────────────────────────────────────────────────────────");
            Console.WriteLine();
        });
    }

    /// <summary>
    /// A retry POST that carries a body reaches the controller, which
    /// proves the routing and the pipeline are exercised at all.
    /// </summary>
    /// <remarks>
    /// This is the control for the observation above. If a body-bearing
    /// request produced a different status than the body-less one, the
    /// difference would be attributable to the body rather than to the
    /// route.
    /// </remarks>
    private static void RegisterBodyBearingObservation()
    {
        TestRunner.Test(Suite, "A body-bearing retry POST reaches the controller", async () =>
        {
            await using var server = await RoutingServer.StartAsync();
            using var client = server.CreateAuthenticatedClient();

            var jobId = Guid.NewGuid();

            using var response = await client.PostAsync(
                $"/api/admin/ai-generation-jobs/{jobId}/retry",
                new StringContent(
                    "{\"steamAppId\":730,\"productName\":\"Nebula Drift\"}",
                    System.Text.Encoding.UTF8,
                    "application/json"));

            Assert.Equal(503, (int)response.StatusCode,
                "a body-bearing request reaches the controller, which answers with its own feature gate");
        });
    }

    // ---------------------------------------------------------------------
    // The in-process host
    // ---------------------------------------------------------------------

    /// <summary>
    /// A minimal host that wires the production JWT authentication and
    /// registers the real controllers through the real MVC pipeline.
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
            // explicitly.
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
