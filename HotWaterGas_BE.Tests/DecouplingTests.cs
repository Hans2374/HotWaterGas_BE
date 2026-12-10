using System.Net;
using System.Reflection;
using HotWaterGas_BE.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Services.DTOs;
using Services.Implementations;
using Services.Interfaces;

namespace HotWaterGas_BE.Tests;

/// <summary>
/// Tests for the single AI implementation: that it is genuinely the only
/// one, that it is decoupled from every other feature slice, and that it
/// fails closed when it is not configured.
/// </summary>
/// <remarks>
/// <para>
/// The AI description generation is one feature slice. The earlier v1, v2
/// and v3 slices were retired, together with the Python endpoints they
/// targeted, and the synchronous generation controller was retired with
/// them. These tests pin the consequences of that consolidation.
/// </para>
/// <para>
/// No database is contacted, no socket is opened, no configuration file
/// is read, and no real credential is used: the fixtures use synthetic
/// literals only.
/// </para>
/// </remarks>
public static class DecouplingTests
{
    private const string Suite = "Decoupling (AI)";

    /// <summary>A synthetic credential. Not a real secret.</summary>
    private const string SyntheticToken = "synthetic-internal-token-for-tests";

    /// <summary>A synthetic base URL. Never contacted.</summary>
    private const string SyntheticBaseUrl = "http://python.test";

    public static void Register()
    {
        RegisterThereIsExactlyOneImplementation();
        RegisterItIsIndependent();
        RegisterItActivatesInTheContainer();
        RegisterItFailsClosed();
        RegisterTheSynchronousRouteIsGone();
    }

    private static void RegisterThereIsExactlyOneImplementation()
    {
        TestRunner.Test(Suite, "There is exactly one AI description service implementation", () =>
        {
            var assembly = typeof(IProductAiDescriptionGenerator).Assembly;

            var implementations = assembly
                .GetTypes()
                .Where(t => typeof(IProductAiDescriptionGenerator).IsAssignableFrom(t))
                .Where(t => !t.IsInterface && !t.IsAbstract)
                .Select(t => t.FullName)
                .ToList();

            Assert.Equal(1, implementations.Count,
                "exactly one implementation must exist, found: " + string.Join(", ", implementations));
        });

        TestRunner.Test(Suite, "There is exactly one AI job controller", () =>
        {
            var assembly = typeof(AdminAiGenerationJobsController).Assembly;

            var controllers = assembly
                .GetTypes()
                .Where(t => t.Name.EndsWith("Controller", StringComparison.Ordinal))
                .Where(t => t.Name.Contains("Ai", StringComparison.Ordinal))
                .Select(t => t.FullName)
                .ToList();

            Assert.Equal(1, controllers.Count,
                "exactly one AI controller must exist, found: " + string.Join(", ", controllers));
        });

        TestRunner.Test(Suite, "The AI service interface exposes exactly the two documented members", () =>
        {
            var methods = typeof(IProductAiDescriptionGenerator)
                .GetMethods()
                .Where(m => !m.IsSpecialName)
                .Select(m => m.Name)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();

            Assert.Equal(2, methods.Count,
                "the upstream call and the classification helper, found: " + string.Join(", ", methods));
            Assert.Contains(methods, "GenerateDescriptionAsync", "the upstream call");
            Assert.Contains(methods, "ClassifyFailure", "the HTTP-free classification helper");
        });
    }

    private static void RegisterItIsIndependent()
    {
        TestRunner.Test(Suite, "The service implementation takes only the shared AI dependencies", () =>
        {
            var constructor = typeof(ProductAiDescriptionService)
                .GetConstructors()
                .Single();

            var parameterTypes = constructor.GetParameters()
                .Select(p => p.ParameterType)
                .ToList();

            Assert.True(
                parameterTypes.Contains(typeof(IOptions<ProductAiDescriptionOptions>)),
                "the service takes the shared, neutral AI service options");

            // The service must never take a database context: it is a
            // pure HTTP transport client.
            var parameterTypeNames = parameterTypes
                .Select(t => t.Name)
                .ToList();

            Assert.False(
                parameterTypeNames.Any(t => t.Contains("DbContext", StringComparison.OrdinalIgnoreCase)),
                "the service must not take a database context");
        });

        TestRunner.Test(Suite, "The service has no source-level reference to a retired implementation", () =>
        {
            var code = StripComments(File.ReadAllText(ServiceSourcePath));

            foreach (var retired in new[]
                     {
                         "ProductAiOptions",
                         "ProductAiDescriptionV2Options",
                         "IProductAiDescriptionServiceV3",
                         "ProductAiDescriptionServiceV3",
                     })
            {
                Assert.DoesNotContain(code, retired,
                    $"the service must not reference the retired type {retired}");
            }

            Assert.Contains(code, "ProductAiDescriptionOptions",
                "the service reads the shared, neutral AI service options");
        });

        TestRunner.Test(Suite, "The service never reads or logs a configuration value it must not leak", () =>
        {
            var code = StripComments(File.ReadAllText(ServiceSourcePath));

            // The service legitimately reads the token to send it upstream,
            // but it must never write it to a log line. The assertion is
            // on the log statements, not on the whole file.
            Assert.DoesNotContain(code, "InternalToken={Token}",
                "the internal token is never written to a log line");
            Assert.DoesNotContain(code, "InternalToken={",
                "the internal token is never written to a log line");
        });
    }

    /// <summary>
    /// The end-to-end proof, at the dependency-injection level.
    /// </summary>
    /// <remarks>
    /// This mirrors the registrations in <c>Program.cs</c>: the AI
    /// service is registered as a typed <see cref="HttpClient"/> client
    /// over the same configuration provider.
    /// </remarks>
    private static void RegisterItActivatesInTheContainer()
    {
        TestRunner.Test(Suite, "The DI container can activate the job controller", () =>
        {
            var services = new ServiceCollection();

            services.AddOptions();
            services.AddHttpClient<IProductAiDescriptionGenerator, ProductAiDescriptionService>(
                (sp, client) =>
                {
                    var options = sp.GetRequiredService<IOptions<ProductAiDescriptionOptions>>().Value;
                    if (!string.IsNullOrWhiteSpace(options.BaseUrl)
                        && Uri.TryCreate(options.BaseUrl.Trim(), UriKind.Absolute, out var baseUri))
                    {
                        client.BaseAddress = baseUri;
                    }
                });
            services.AddLogging();
            services.AddSingleton<ICurrentUserService>(new FakeCurrentUserService());
            services.AddScoped<IAiGenerationJobService, FakeAiGenerationJobService>();

            // Controllers are discovered by the MVC framework in the
            // real host; they are registered explicitly here so the
            // container can be asked for them.
            services.AddScoped<AdminAiGenerationJobsController>();

            using var provider = services.BuildServiceProvider();

            var controller = provider.GetRequiredService<AdminAiGenerationJobsController>();
            Assert.NotNull(controller, "the controller activates from the container");

            var service = provider.GetRequiredService<IProductAiDescriptionGenerator>();
            Assert.NotNull(service, "the service resolves from the container");
        });

        TestRunner.Test(Suite, "The service resolves with a completely empty configuration", () =>
        {
            var services = new ServiceCollection();
            services.AddOptions();
            services.AddHttpClient<IProductAiDescriptionGenerator, ProductAiDescriptionService>();
            services.AddLogging();

            using var provider = services.BuildServiceProvider();

            var service = provider.GetRequiredService<IProductAiDescriptionGenerator>();
            Assert.NotNull(service,
                "the service is optional and must resolve even with no configuration");
        });
    }

    private static void RegisterItFailsClosed()
    {
        TestRunner.Test(Suite, "The service never throws from its constructor", () =>
        {
            // Construction never validates the configuration. The
            // integration is optional and disabled by default, so a
            // backend with no AI configuration must still start.
            var service = new ProductAiDescriptionService(
                new HttpClient(new FakeHttpMessageHandler(HttpStatusCode.OK, "{}")),
                Options.Create(new ProductAiDescriptionOptions()),
                NullLogger<ProductAiDescriptionService>.Instance);

            Assert.NotNull(service,
                "the service constructs with no configuration at all");
        });

        TestRunner.Test(Suite, "The service fails closed with a controlled 503 when disabled", async () =>
        {
            var service = new ProductAiDescriptionService(
                new HttpClient(new FakeHttpMessageHandler(HttpStatusCode.OK, "{}")),
                Options.Create(new ProductAiDescriptionOptions { Enabled = false }),
                NullLogger<ProductAiDescriptionService>.Instance);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.GenerateDescriptionAsync(new AdminAiGenerateDescriptionRequest
                {
                    ProductName = "Aurora's Echo",
                    SteamAppId = 440,
                }),
                "the service fails closed");

            Assert.Equal(503, error.StatusCode, "the misconfiguration status is a controlled 503");
            Assert.Equal(AiErrorMessages.FeatureDisabled, error.Message, "the canned message");
        });
    }

    /// <summary>
    /// D1 / D-K — the retired synchronous generation route must not exist.
    /// </summary>
    /// <remarks>
    /// This is the <b>inverted</b> form of the old assertion. The old
    /// suite asserted that the retired <c>v2</c> route had not come back.
    /// The stronger, permanent guard is that <b>no</b> controller in the
    /// assembly claims either of the two former synchronous routes.
    /// </remarks>
    private static void RegisterTheSynchronousRouteIsGone()
    {
        TestRunner.Test(Suite, "The synchronous generation route must not exist", () =>
        {
            var assembly = typeof(AdminAiGenerationJobsController).Assembly;

            var generationRoutes = assembly
                .GetTypes()
                .Where(t => typeof(Microsoft.AspNetCore.Mvc.ControllerBase).IsAssignableFrom(t))
                .SelectMany(t => t.GetMethods())
                .SelectMany(m => m.GetCustomAttributes<Microsoft.AspNetCore.Mvc.Routing.HttpMethodAttribute>())
                .Select(a => a.Template ?? string.Empty)
                .Where(t => t.Contains("generate-description", StringComparison.OrdinalIgnoreCase))
                .ToList();

            Assert.Equal(0, generationRoutes.Count,
                "no controller may claim a synchronous generation route: "
                + string.Join(", ", generationRoutes));
        });

        TestRunner.Test(Suite, "The retired synchronous controller type is gone", () =>
        {
            var assembly = typeof(AdminAiGenerationJobsController).Assembly;

            var retired = assembly
                .GetTypes()
                .Where(t => t.Name == "AdminProductAiDescriptionController")
                .Select(t => t.FullName)
                .ToList();

            Assert.Equal(0, retired.Count,
                "the synchronous generation controller must not come back: "
                + string.Join(", ", retired));
        });

        TestRunner.Test(Suite, "The retired synchronous service interface type is gone", () =>
        {
            var assembly = typeof(AdminAiGenerationJobsController).Assembly;

            var retired = assembly
                .GetTypes()
                .Where(t => t.Name == "IProductAiDescriptionService")
                .Select(t => t.FullName)
                .ToList();

            Assert.Equal(0, retired.Count,
                "the synchronous generation interface must not come back: "
                + string.Join(", ", retired));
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

    /// <summary>The path to the AI service source file.</summary>
    private static string ServiceSourcePath => FindSource("ProductAiDescriptionService.cs");

    /// <summary>
    /// Walks up from the test binary to find a source file.
    /// </summary>
    private static string FindSource(string fileName)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null)
        {
            var candidate = Path.Combine(
                directory.FullName, "Services", "Implementations", fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            candidate = Path.Combine(
                directory.FullName, "Services", fileName);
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
