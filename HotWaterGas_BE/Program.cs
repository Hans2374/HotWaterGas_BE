using HotWaterGas_BE.Background;
using HotWaterGas_BE.Config;
using HotWaterGas_BE.Hubs;
using HotWaterGas_BE.Middleware;
using HotWaterGas_BE.Notifications;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi.Models;
using Repos;
using Repos.Models;
using Services;
using Services.DTOs;
using Services.Implementations;
using Services.Interfaces;

var builder = WebApplication.CreateBuilder(args);

// ── Request-URL logging guard ───────────────────────────────────────────────────
//
// The SignalR hub's WebSocket URL carries the Admin's access token as the
// "access_token" query parameter, because the browser's WebSocket API
// cannot set an Authorization header. ASP.NET Core's hosting diagnostics
// logger writes the request's full URL — query string included — at
// Information level, so an unguarded host would write that bearer token
// to disk on every connection.
//
// The "Request starting" line is written BEFORE the request pipeline runs,
// so no middleware can prevent it. The category's own log level is the
// only lever, and it is pulled here.
//
// The trade-off: the host no longer writes one request line per request.
// That is recorded in the S5 implementation report.
RequestUrlLoggingGuard.SuppressRequestUrlLogging(builder.Logging);

// ── Kestrel Configuration ──────────────────────────────────────────────────────
// Production (Render/Docker): Listen on HTTP only with Render's PORT env var.
// HTTPS is terminated at the platform/load balancer layer before reaching the container.
// Development: Let launchSettings.json or default behavior handle HTTPS.
if (!builder.Environment.IsDevelopment())
{
    var port = Environment.GetEnvironmentVariable("PORT") ?? "8080";
    builder.WebHost.ConfigureKestrel(options =>
    {
        options.ListenAnyIP(int.Parse(port));
    });
}

// ── Forwarded Headers Configuration ─────────────────────────────────────────────
// MUST be first to handle scheme/host normalization before any middleware runs
// Critical for OAuth callback when behind proxies or different ports
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    // Only trust localhost proxy (Kestrel/VS)
    options.KnownNetworks.Clear();
    options.KnownProxies.Clear();
});

// ── Configuration Loading ───────────────────────────────────────────────────────
// ASP.NET Core Configuration reads environment variables natively.
// Environment variables use __ prefix to override nested JSON config:
//   ConnectionStrings__DefaultConnection
//   Jwt__Key
//   etc.
//
// For Render/Docker: Set environment variables directly in dashboard
// For local dev: Copy .env.example to .env and use a launch profile

// Add environment variables to configuration (ASP.NET Core native support)
builder.Configuration.AddEnvironmentVariables();

// Add environment-specific settings override (e.g., appsettings.Development.json)
var envSpecificSettings = $"appsettings.{builder.Environment.EnvironmentName}.json";
if (File.Exists(Path.Combine(builder.Environment.ContentRootPath, envSpecificSettings)))
{
    builder.Configuration.AddJsonFile(envSpecificSettings, optional: true, reloadOnChange: true);
}

// ── Database Configuration ───────────────────────────────────────────────────────
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException(
        "ConnectionStrings:DefaultConnection is not configured. " +
        "Set the ConnectionStrings__DefaultConnection environment variable " +
        "or add a DefaultConnection to appsettings.json.");
}

builder.Services.AddDbContext<HotWaterGasDBContext>(options =>
    options.UseNpgsql(connectionString));

// ── CORS Configuration ──────────────────────────────────────────────────────────
// Get allowed origins from configuration (supports environment variables)
var allowedOrigins = builder.Configuration.GetSection("CORS:AllowedOrigins").Get<string[]>()
    ?? new[] { "http://localhost:5173", "https://localhost:7140", "https://hot-water-gas-fe.vercel.app" };

builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowFrontend", policy =>
    {
        policy.WithOrigins(allowedOrigins)
              .AllowAnyMethod()
              .AllowAnyHeader()
              .AllowCredentials();
    });
});

builder.Services.AddControllers();
builder.Services.AddHttpContextAccessor();

// ── SignalR ─────────────────────────────────────────────────────────────────────
//
// The AI-generation hub's real-time notifications. The hub itself carries
// [Authorize(Roles = "Admin")], and the route is mapped AFTER the
// authentication and authorization middleware below, so the policy is
// enforced by the framework rather than by the hub's own code.
//
// SignalR registers no user-hosted service, so this registration does not
// change the hosted-service ordering that the worker depends on.
builder.Services.AddSignalR();
// ── AI Service Integrations ─────────────────────────────────────────────
// The HotWaterGas_AI Python service integrations: the AI description
// generation and the Steam Store Search.
//
// The shared AI service connection is consolidated into ONE neutral options
// model, ProductAiDescriptionOptions, bound to the canonical "Ai:Service"
// section (Ai__Service__* environment variables). It is bound EXACTLY
// ONCE: the description generation path and the Steam Store Search talk to
// the SAME Python service and therefore to the SAME credential, so they share
// that one binding for the base URL and the internal token.
//
// The resolution is deterministic and resolved PER SETTING, implemented in
// exactly one place: ProductAiDescriptionOptionsSetup. The canonical
// "Ai:Service" section wins. The legacy "Ai:DescriptionV3" and
// "Ai:DescriptionV2" sections are consulted as fallbacks, so a deployment
// that has not migrated yet keeps working unchanged.
//
// The Steam-specific settings (its enable switch and its bounded timeout)
// stay in their own "Ai:SteamSearch" section.
//
// See AI_CONFIGURATION_MIGRATION.md for the migration procedure.
builder.Services.AddAiServices(builder.Configuration);

// ── DataProtection Configuration ──────────────────────────────────────────────────
// Required for OAuth correlation cookies to persist across app restarts
// Without this, correlation cookies are invalidated on each restart, causing
// "oauth state was missing or invalid" errors during OAuth flow
// Keys are stored in the Postgres database so they survive redeploys and instance restarts
builder.Services.AddDataProtection()
    .PersistKeysToDbContext<HotWaterGasDBContext>()
    .SetApplicationName("HotWaterGas");

builder.Services.AddRepos();
builder.Services.AddServs();
builder.Services.AddAuthOptions(builder.Configuration);

// The liveness and readiness health checks' configuration. The section is
// "Health", and it carries the readiness check's bounded timeout — no
// credential.
builder.Services.AddHealthCheckOptions(builder.Configuration);

// ── The AI generation job startup gate ────────────────────────────────────────
//
// The gate that verifies the AI generation job subsystem's schema
// prerequisite before the host starts serving. It is a singleton: it
// holds a scope factory, the options and a logger, and it opens and
// disposes a scope per check.
//
// The gate is resolved — and run — after the app is built, below, so that
// it observes exactly the container the application runs with.
builder.Services.AddSingleton<AiGenerationJobStartupGate>();

// The asynchronous AI generation job subsystem's configuration. The section
// is "Ai:Job" (singular). The effective job switch is the conjunction of
// the shared master switch and the job switch, and it is resolved in
// exactly one place — AiGenerationJobOptions.EffectiveJobEnabled.
//
// This registers the CONFIGURATION only. The worker and the cleanup service
// are hosted services and are registered in a later stage.
builder.Services.AddAiJobOptions(builder.Configuration);

// ── The AI generation notifier ────────────────────────────────────────────────
//
// The worker's notification path. The notifier publishes a MINIMAL,
// metadata-only payload to the owning Admin's SignalR group after a state
// change has been persisted.
//
// The lifetime is a SINGLETON, because the worker that consumes it is a
// singleton: a scoped service must never enter the worker's constructor.
// The implementation depends only on IHubContext<AiGenerationHub>, which
// ASP.NET Core registers as a singleton.
builder.Services.AddSingleton<IAiGenerationNotifier, AiGenerationSignalRNotifier>();

// ── The retention cleanup service ─────────────────────────────────────────
// The hosted service that sweeps the terminal AI generation jobs whose
// retention window has closed.
//
// It is a maintenance task, NOT a job: it is deliberately NOT gated by the
// job switch, because retention must keep running even when job
// processing is off, or terminal rows would accumulate indefinitely.
//
// The registration ORDER matters, and it is the mirror image of the
// worker's: hosted services are stopped in LIFO order, so this service is
// registered BEFORE the worker in order to be stopped AFTER it. The worker
// therefore drains its in-flight generation and releases its slot before
// the sweeper is asked to stop.
//
// The cleanup service MUST tolerate being stopped with an already-
// cancelled token: the worker's StopAsync may return because the shared
// host deadline expired, in which case the host's token is already
// cancelled by the time this service's StopAsync is invoked. The service
// therefore treats a cancellation as its normal exit path.
//
// The service is a singleton and holds no scoped service: it injects
// IServiceScopeFactory and creates a fresh scope per sweep tick.
builder.Services.AddHostedService<AiGenerationJobCleanupService>();

// ── The AI generation worker ──────────────────────────────────────────────
// The background worker that executes the asynchronous AI description-
// generation jobs. Exactly ONE instance is registered: the worker is the
// single sequential loop that keeps "one global generation at a time"
// true WITHIN one process.
//
// That guarantee does NOT extend across processes. It depends on the
// single-backend-instance deployment constraint, and the worker contains
// no multi-instance coordination of any kind — no Redis, no broker, no
// advisory lock. A deployment that scales out must keep exactly one
// instance running the worker.
//
// The registration ORDER matters: hosted services are stopped in LIFO
// order, so registering the worker LAST among the user-hosted services
// means it is stopped FIRST. The retention cleanup service above is
// registered BEFORE this call, so it is stopped after the worker.
builder.Services.AddHostedService<AiGenerationWorker>();

builder.Services.AddHttpClient<IEmailService, MailerSendEmailService>(client =>
{
    client.BaseAddress = new Uri("https://api.mailersend.com/v1/");
});
builder.Services.AddJwtAuthentication(builder.Configuration);

// Register Cloudinary configuration — must be before app.Build()
builder.Services.Configure<Services.DTOs.CloudinaryOptions>(
    builder.Configuration.GetSection("Cloudinary"));

// ── Swagger Configuration ────────────────────────────────────────────────────────
// Only enable Swagger in Development environment
var enableSwagger = builder.Configuration.GetValue<bool>("ASPNETCORE_ENABLE_SWAGGER",
    builder.Environment.IsDevelopment());

if (enableSwagger)
{
    builder.Services.AddEndpointsApiExplorer();
    builder.Services.AddSwaggerGen(options =>
    {
        options.SwaggerDoc("v1", new() { Title = "HotWaterGas API", Version = "v1" });

        // JWT Bearer authentication security definition
        options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
        {
            Description = "JWT Authorization header using the Bearer scheme. Enter 'Bearer' [space] and then your token in the text input below.",
            Name = "Authorization",
            In = ParameterLocation.Header,
            Type = SecuritySchemeType.Http,
            Scheme = "bearer",
            BearerFormat = "JWT"
        });

        // Apply security requirement globally to all operations
        options.AddSecurityRequirement(new OpenApiSecurityRequirement
        {
            {
                new OpenApiSecurityScheme
                {
                    Reference = new OpenApiReference
                    {
                        Type = ReferenceType.SecurityScheme,
                        Id = "Bearer"
                    }
                },
                Array.Empty<string>()
            }
        });

        // Tell Swagger that [FromForm] IFormFile parameters are file uploads
        options.OperationFilter<FormFileOperationFilter>();
    });
}
else
{
    // Still need AddEndpointsApiExplorer for minimalapi fallback, but skip SwaggerGen
    builder.Services.AddEndpointsApiExplorer();
}

// ── Startup validation: MailerSend ─────────────────────────────────────────────
var mailerSendApiToken = builder.Configuration["MailerSend:ApiToken"] ?? string.Empty;
var mailerSendFromEmail = builder.Configuration["MailerSend:FromEmail"] ?? string.Empty;
var mailerSendFromName = builder.Configuration["MailerSend:FromName"] ?? string.Empty;

var missingMailerSendKeys = new List<string>();
if (string.IsNullOrWhiteSpace(mailerSendApiToken)) missingMailerSendKeys.Add("ApiToken");
if (string.IsNullOrWhiteSpace(mailerSendFromEmail)) missingMailerSendKeys.Add("FromEmail");
if (string.IsNullOrWhiteSpace(mailerSendFromName)) missingMailerSendKeys.Add("FromName");

if (missingMailerSendKeys.Count > 0)
{
    throw new InvalidOperationException($"MailerSend configuration missing: {string.Join(", ", missingMailerSendKeys)}");
}

// ── Startup validation: Cloudinary ─────────────────────────────────────────────
var cloudinaryCloudName = builder.Configuration["Cloudinary:CloudName"] ?? string.Empty;
var cloudinaryApiKey = builder.Configuration["Cloudinary:ApiKey"] ?? string.Empty;
var cloudinaryApiSecret = builder.Configuration["Cloudinary:ApiSecret"] ?? string.Empty;

var missingCloudinaryKeys = new List<string>();
if (string.IsNullOrWhiteSpace(cloudinaryCloudName)) missingCloudinaryKeys.Add("CloudName");
if (string.IsNullOrWhiteSpace(cloudinaryApiKey)) missingCloudinaryKeys.Add("ApiKey");
if (string.IsNullOrWhiteSpace(cloudinaryApiSecret)) missingCloudinaryKeys.Add("ApiSecret");

// Warn but do not block startup — image upload endpoint will return 502 when invoked without credentials
if (builder.Environment.IsDevelopment())
{
    if (missingCloudinaryKeys.Count > 0)
    {
        Console.WriteLine($"[Cloudinary.Config] WARNING: Missing keys: {string.Join(", ", missingCloudinaryKeys)}. Image upload will fail until credentials are set.");
    }
    else
    {
        var maskedKey = cloudinaryApiKey.Length > 4
            ? $"{cloudinaryApiKey[..4]}***"
            : "****";
        Console.WriteLine($"[Cloudinary.Config] CloudName={cloudinaryCloudName} ApiKeyPrefix={maskedKey}");
    }
}

// ── Build app (freezes service collection) ─────────────────────────────────────
var app = builder.Build();

// ── Startup validation: the AI generation job schema prerequisite ──────────────
//
// The AI generation job subsystem is enabled or disabled by exactly one
// switch: AiGenerationJobOptions.EffectiveJobEnabled, the conjunction of
// the shared master switch and the job switch. The gate reads that one
// property, so it can never disagree with the worker about whether the
// subsystem is running.
//
// When the subsystem is ON, the gate runs ONE read-only catalog check to
// confirm that the required "AiGenerationJobs" table resolves through the
// application's effective PostgreSQL search_path. When it does not, the
// host refuses to start. The alternative is a running backend whose AI
// job subsystem fails on its first query, with the failure surfacing as a
// worker error that is swallowed and retried forever.
//
// When the subsystem is OFF, the table is not a prerequisite: the check is
// not performed and startup is not blocked.
//
// This check runs BEFORE app.Run(), and therefore before any hosted
// service starts. The background worker never observes a missing table.
//
// The check is strictly read-only: it issues one SELECT against the
// catalog. It creates, alters and drops nothing, writes no row, and never
// runs a migration.
{
    var aiStartupGate = app.Services.GetRequiredService<AiGenerationJobStartupGate>();

    var aiStartupResult = await aiStartupGate.RunAsync();

    var aiBlockingException =
        AiGenerationJobStartupGate.CreateBlockingException(aiStartupResult);

    if (aiBlockingException is not null)
    {
        // The gate already logged the diagnostic. The exception stops the
        // host, and the process exits non-zero, which is what a container
        // orchestrator needs in order to restart or roll back.
        throw aiBlockingException;
    }
}

// ── Hosting Diagnostics ────────────────────────────────────────────────────────
var isDev = builder.Environment.IsDevelopment();
var listeningPort = isDev ? "7140 (VS HTTPS)" : (Environment.GetEnvironmentVariable("PORT") ?? "8080");
var httpsHandler = isDev ? "Visual Studio dev certificate" : "Platform/Load Balancer (Render)";

app.Logger.LogInformation("[Hosting] Environment: {Environment}", builder.Environment.EnvironmentName);
app.Logger.LogInformation("[Hosting] Listening on: http://0.0.0.0:{Port}", listeningPort);
app.Logger.LogInformation("[Hosting] HTTPS handled by: {HttpsHandler}", httpsHandler);

// ── Forwarded Headers (MUST be first) ─────────────────────────────────────────
app.UseForwardedHeaders();

// ── HTTPS Redirection ──────────────────────────────────────────────────────────
var forceHttps = builder.Configuration.GetValue<bool>("ASPNETCORE_FORCE_HTTPS_REDIRECTION",
    !builder.Environment.IsDevelopment());

if (forceHttps)
{
    app.UseHttpsRedirection();
}

// ── CORS ───────────────────────────────────────────────────────────────────────
app.UseCors("AllowFrontend");

// ── Authentication & Authorization ──────────────────────────────────────────────
app.UseAuthentication();
app.UseAuthorization();

// ── Exception Handling (MUST be after auth pipeline) ───────────────────────────
app.UseMiddleware<ExceptionHandlingMiddleware>();

// ── Swagger UI (after all other middleware - route-based) ───────────────────────
if (enableSwagger)
{
    app.UseSwagger();
    app.UseSwaggerUI(options =>
    {
        options.SwaggerEndpoint("/swagger/v1/swagger.json", "HotWaterGas API v1");
        options.RoutePrefix = "swagger";
    });
}

// ── Health Check Endpoints (for Docker/Render) ──────────────────────────────────
//
// Two endpoints, two different questions:
//
//   GET /health       → liveness.  Is the process alive and able to
//                       respond to HTTP? It consults NO dependency, so it
//                       stays 200 while the database is unavailable. A
//                       failure here means "restart this container".
//
//   GET /health/ready → readiness. Can the instance reach the database it
//                       needs to serve? The check is read-only and
//                       bounded by a timeout, so this endpoint can never
//                       hang. A failure here means "take this instance out
//                       of rotation" — NOT "restart it".
//
// Keeping them separate is what prevents a database outage from being
// mistaken for a dead process, which would make the orchestrator restart
// every backend container and turn a dependency outage into a
// self-inflicted one.
app.MapHealthCheckEndpoints();

app.MapControllers();

// ── The AI generation hub ──────────────────────────────────────────────────────
//
// The real-time notification endpoint. It is mapped HERE, after
// UseAuthentication and UseAuthorization, so the hub's [Authorize(Roles =
// "Admin")] policy is enforced by the authorization middleware.
//
// The route is the hub's own constant, so the JWT query-token extraction
// and the route can never drift apart: the query token is accepted on
// exactly this path and nowhere else.
app.MapHub<AiGenerationHub>(AiGenerationHub.RoutePath);

app.Run();
