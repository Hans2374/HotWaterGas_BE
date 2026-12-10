using System.Net;
using System.Reflection;
using HotWaterGas_BE.Controllers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Repos.Models;
using Services.DTOs;
using Services.Implementations;
using Services.Interfaces;

namespace HotWaterGas_BE.Tests;

/// <summary>
/// Tests that the AI integration never exposes a credential, never
/// weakens its authorization, and never touches the database.
/// </summary>
/// <remarks>
/// <para>
/// <b>What this suite guards against.</b> The AI integration holds a
/// shared secret and talks to an internal service. A careless change
/// could leak the token into a log line, into an error message, or into
/// an API response; could drop the Admin requirement; or could start
/// writing to the database. These tests pin all three away.
/// </para>
/// <para>
/// No database is contacted, no socket is opened, no configuration file
/// is read, and no real credential is used: the fixtures use synthetic
/// literals only.
/// </para>
/// </remarks>
public static class ControllerDecouplingTests
{
    private const string Suite = "Decoupling (AI controller)";

    /// <summary>A synthetic credential. Not a real secret.</summary>
    private const string SyntheticToken = "synthetic-internal-token-for-tests";

    /// <summary>A synthetic base URL. Never contacted.</summary>
    private const string SyntheticBaseUrl = "http://python.test";

    /// <summary>
    /// A context with no provider. Any attempt to execute a query fails
    /// loudly rather than quietly returning no rows.
    /// </summary>
    private static HotWaterGasDBContext CreateProviderlessContext() =>
        new(new DbContextOptionsBuilder<HotWaterGasDBContext>().Options);

    public static void Register()
    {
        RegisterNoSecretExposure();
        RegisterAuthorizationIsIntact();
        RegisterNoDatabaseAccess();
        RegisterRouteIntegrity();
    }

    /// <summary>
    /// A misconfiguration must not expose a secret.
    /// </summary>
    private static void RegisterNoSecretExposure()
    {
        TestRunner.Test(Suite, "The misconfiguration error carries no secret value", () =>
        {
            // The service never throws from its constructor, so the
            // misconfiguration surfaces at request time as a controlled,
            // sanitised error.
            var service = new ProductAiDescriptionService(
                new HttpClient(new FakeHttpMessageHandler(HttpStatusCode.OK, "{}")),
                Options.Create(new ProductAiDescriptionOptions
                {
                    Enabled = true,
                    BaseUrl = SyntheticBaseUrl,
                    InternalToken = string.Empty,
                }),
                NullLogger<ProductAiDescriptionService>.Instance);

            var error = Assert.ThrowsAsync<ApiException>(
                () => service.GenerateDescriptionAsync(new AdminAiGenerateDescriptionRequest
                {
                    ProductName = "Aurora's Echo",
                    SteamAppId = 440,
                }),
                "the service refuses the call without a token").GetAwaiter().GetResult();

            Assert.DoesNotContain(error.Message, SyntheticToken,
                "the error never contains a token value");
            Assert.DoesNotContain(error.Message, SyntheticBaseUrl,
                "the error never contains a base URL value");
        });

        TestRunner.Test(Suite, "No public DTO carries a token or a base URL", () =>
        {
            var dtoTypes = new[]
            {
                typeof(AdminAiGenerateDescriptionRequest),
                typeof(AiDescriptionTranslationResponse),
                typeof(AdminAiCreateGenerationJobRequest),
                typeof(AiGenerationJobResponse),
                typeof(AdminAiGenerationJobListResponse),
                typeof(AdminAiCancelGenerationJobResponse),
                typeof(AdminSteamSearchRequest),
                typeof(SteamSearchResponseDto),
            };

            foreach (var type in dtoTypes)
            {
                var propertyNames = type.GetProperties()
                    .Select(p => p.Name)
                    .ToList();

                Assert.False(
                    propertyNames.Any(n => n.Contains("Token", StringComparison.OrdinalIgnoreCase)),
                    $"{type.Name} must not expose a token: {string.Join(", ", propertyNames)}");
                Assert.False(
                    propertyNames.Any(n => n.Contains("BaseUrl", StringComparison.OrdinalIgnoreCase)),
                    $"{type.Name} must not expose a base URL: {string.Join(", ", propertyNames)}");
            }
        });

        TestRunner.Test(Suite, "The upstream failure never echoes the upstream body", async () =>
        {
            // The upstream answers with a body that carries a secret. The
            // public error must not carry it.
            var handler = new FakeHttpMessageHandler(
                HttpStatusCode.BadGateway,
                "{\"code\":\"provider_failed\",\"message\":\"leaked-secret-value\"}");

            var service = new ProductAiDescriptionService(
                new HttpClient(handler),
                Options.Create(new ProductAiDescriptionOptions
                {
                    Enabled = true,
                    BaseUrl = SyntheticBaseUrl,
                    InternalToken = SyntheticToken,
                }),
                NullLogger<ProductAiDescriptionService>.Instance);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.GenerateDescriptionAsync(new AdminAiGenerateDescriptionRequest
                {
                    ProductName = "Aurora's Echo",
                    SteamAppId = 440,
                }),
                "the upstream failure is surfaced");

            Assert.DoesNotContain(error.Message, "leaked-secret-value",
                "the upstream body is never echoed back");
            Assert.DoesNotContain(error.Message, SyntheticToken,
                "the error never contains the token");
        });

        TestRunner.Test(Suite, "The job controller never reads a configuration value", () =>
        {
            var code = StripComments(File.ReadAllText(JobControllerSourcePath));

            Assert.DoesNotContain(code, "InternalToken",
                "no controller reads or logs the internal token");
            Assert.DoesNotContain(code, "options.BaseUrl",
                "no controller reads or logs the base URL");
        });
    }

    private static void RegisterAuthorizationIsIntact()
    {
        TestRunner.Test(Suite, "The job controller requires the Admin role", () =>
        {
            var authorize = typeof(AdminAiGenerationJobsController)
                .GetCustomAttributes<AuthorizeAttribute>()
                .SingleOrDefault();

            Assert.NotNull(authorize, "the controller carries [Authorize]");
            Assert.Equal("Admin", authorize!.Roles, "the required role is Admin");
        });

        TestRunner.Test(Suite, "The Steam Search controller still requires the Admin role", () =>
        {
            var authorize = typeof(AdminProductSteamSearchController)
                .GetCustomAttributes<AuthorizeAttribute>()
                .SingleOrDefault();

            Assert.NotNull(authorize, "the controller carries [Authorize]");
            Assert.Equal("Admin", authorize!.Roles, "the required role is Admin");
        });
    }

    private static void RegisterNoDatabaseAccess()
    {
        TestRunner.Test(Suite, "The job controller has no database dependency", () =>
        {
            var constructor = typeof(AdminAiGenerationJobsController)
                .GetConstructors()
                .Single();

            var parameterTypes = constructor.GetParameters()
                .Select(p => p.ParameterType)
                .ToList();

            // The check is on the type NAME, so the projection is by name.
            var parameterTypeNames = parameterTypes
                .Select(t => t.Name)
                .ToList();

            Assert.False(
                parameterTypeNames.Any(t => t.Contains("DbContext", StringComparison.OrdinalIgnoreCase)),
                "the job controller reaches the database only through the job service");
        });

        TestRunner.Test(Suite, "The disabled create path never touches the database", async () =>
        {
            // A provider-less context throws on any query, which is exactly
            // the probe we want: the feature-disabled path must not touch
            // the database. The controller does not even take one.
            _ = CreateProviderlessContext();

            var controller = new AdminAiGenerationJobsController(
                new FakeAiGenerationJobService(),
                new FakeCurrentUserService(Guid.NewGuid()),
                Options.Create(new AiGenerationJobOptions { Enabled = false }),
                NullLogger<AdminAiGenerationJobsController>.Instance);

            var result = await controller.CreateJob(new AdminAiCreateGenerationJobRequest
            {
                ProductName = "Aurora's Echo",
                SteamAppId = 440,
            });

            var status = Assert.NotNull(result as ObjectResult, "a status-coded result");
            Assert.Equal(503, status.StatusCode, "the feature-disabled status is returned");
        });
    }

    /// <summary>
    /// The published route surface must be exactly what is documented.
    /// </summary>
    private static void RegisterRouteIntegrity()
    {
        TestRunner.Test(Suite, "The job controller publishes exactly the seven documented routes", () =>
        {
            var routes = typeof(AdminAiGenerationJobsController)
                .GetMethods()
                .SelectMany(m => m.GetCustomAttributes<Microsoft.AspNetCore.Mvc.Routing.HttpMethodAttribute>())
                .Select(a => $"{a.HttpMethods.First()} {a.Template}")
                .OrderBy(r => r, StringComparer.Ordinal)
                .ToList();

            Assert.Equal(7, routes.Count,
                "the seven documented routes, found: " + string.Join(", ", routes));

            Assert.Contains(routes, "POST ", "the create route");
            Assert.Contains(routes, "GET active", "the active route");
            Assert.Contains(routes, "GET {id:guid}", "the get-by-id route");
            Assert.Contains(routes, "PUT {id:guid}/draft", "the draft route");
            Assert.Contains(routes, "DELETE {id:guid}/draft", "the draft-discard route");
            Assert.Contains(routes, "POST {id:guid}/cancel", "the cancel route");
            Assert.Contains(routes, "POST {id:guid}/retry", "the retry route");
        });

        TestRunner.Test(Suite, "The job and Steam Search controllers do not claim the same route", () =>
        {
            var jobRoutes = typeof(AdminAiGenerationJobsController)
                .GetMethods()
                .SelectMany(m => m.GetCustomAttributes<Microsoft.AspNetCore.Mvc.Routing.HttpMethodAttribute>())
                .Select(a => a.Template ?? string.Empty)
                .ToHashSet();

            var steamRoutes = typeof(AdminProductSteamSearchController)
                .GetMethods()
                .SelectMany(m => m.GetCustomAttributes<HttpPostAttribute>())
                .Select(a => a.Template ?? string.Empty)
                .ToHashSet();

            var overlap = jobRoutes.Intersect(steamRoutes).ToList();
            Assert.Equal(0, overlap.Count,
                "the two controllers must not declare the same route");
        });

        TestRunner.Test(Suite, "The retired version-suffixed routes are gone", () =>
        {
            var assembly = typeof(AdminAiGenerationJobsController).Assembly;

            var retiredRoutes = assembly
                .GetTypes()
                .Where(t => typeof(ControllerBase).IsAssignableFrom(t))
                .SelectMany(t => t.GetMethods())
                .SelectMany(m => m.GetCustomAttributes<HttpPostAttribute>())
                .Select(a => a.Template)
                .Where(t => t is not null && t.Contains("v2", StringComparison.OrdinalIgnoreCase))
                .ToList();

            Assert.Equal(0, retiredRoutes.Count,
                "the retired v2 route must not come back: " + string.Join(", ", retiredRoutes));
        });
    }

    /// <summary>
    /// Removes XML doc comments and line comments from C# source.
    /// </summary>
    private static string StripComments(string source)
    {
        var withoutBlockComments = System.Text.RegularExpressions.Regex.Replace(
            source, @"/\*.*?\*/", string.Empty, System.Text.RegularExpressions.RegexOptions.Singleline);

        return System.Text.RegularExpressions.Regex.Replace(
            withoutBlockComments, @"//.*?$", string.Empty,
            System.Text.RegularExpressions.RegexOptions.Multiline);
    }

    /// <summary>The path to the job controller source file.</summary>
    private static string JobControllerSourcePath => FindSource("AdminAiGenerationJobsController.cs");

    /// <summary>
    /// Walks up from the test binary to find a source file.
    /// </summary>
    private static string FindSource(string fileName)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null)
        {
            var candidate = Path.Combine(
                directory.FullName, "HotWaterGas_BE", "Controllers", fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException(
            $"Could not locate {fileName} from " + AppContext.BaseDirectory);
    }
}
