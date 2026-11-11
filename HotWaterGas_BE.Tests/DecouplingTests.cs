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
/// targeted. These tests pin the consequences of that consolidation.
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
    }

    private static void RegisterThereIsExactlyOneImplementation()
    {
        TestRunner.Test(Suite, "There is exactly one AI description service implementation", () =>
        {
            var assembly = typeof(IProductAiDescriptionService).Assembly;

            var implementations = assembly
                .GetTypes()
                .Where(t => typeof(IProductAiDescriptionService).IsAssignableFrom(t))
                .Where(t => !t.IsInterface && !t.IsAbstract)
                .Select(t => t.FullName)
                .ToList();

            Assert.Equal(1, implementations.Count,
                "exactly one implementation must exist, found: " + string.Join(", ", implementations));
        });

        TestRunner.Test(Suite, "There is exactly one AI description controller", () =>
        {
            var assembly = typeof(AdminProductAiDescriptionController).Assembly;

            var controllers = assembly
                .GetTypes()
                .Where(t => t.Name.EndsWith("Controller", StringComparison.Ordinal))
                .Where(t => t.Name.Contains("Ai", StringComparison.Ordinal))
                .Select(t => t.FullName)
                .ToList();

            Assert.Equal(1, controllers.Count,
                "exactly one AI controller must exist, found: " + string.Join(", ", controllers));
        });

        TestRunner.Test(Suite, "The AI service interface exposes exactly one method", () =>
        {
            var methods = typeof(IProductAiDescriptionService)
                .GetMethods()
                .Where(m => !m.IsSpecialName)
                .Select(m => m.Name)
                .ToList();

            Assert.Equal(1, methods.Count,
                "one contract, one method, found: " + string.Join(", ", methods));
            Assert.Equal("GenerateDescriptionAsync", methods[0], "the contract method");
        });
    }

    private static void RegisterItIsIndependent()
    {
        TestRunner.Test(Suite, "The controller takes only the shared AI dependencies", () =>
        {
            var constructor = typeof(AdminProductAiDescriptionController)
                .GetConstructors()
                .Single();

            var parameterTypes = constructor.GetParameters()
                .Select(p => p.ParameterType)
                .ToList();

            Assert.True(
                parameterTypes.Contains(typeof(IOptions<ProductAiDescriptionOptions>)),
                "the controller takes the shared, neutral AI service options");
            Assert.True(
                parameterTypes.Contains(typeof(IProductAiDescriptionService)),
                "the controller takes the single AI service");

            // The controller must never take a database context: it is a
            // pure HTTP orchestrator that returns a translation for review.
            // The check is on the type NAME, so the projection is by name.
            var parameterTypeNames = parameterTypes
                .Select(t => t.Name)
                .ToList();

            Assert.False(
                parameterTypeNames.Any(t => t.Contains("DbContext", StringComparison.OrdinalIgnoreCase)),
                "the controller must not take a database context");
        });

        TestRunner.Test(Suite, "The controller has no source-level reference to a retired implementation", () =>
        {
            var code = StripComments(File.ReadAllText(ControllerSourcePath));

            foreach (var retired in new[]
                     {
                         "ProductAiOptions",
                         "ProductAiDescriptionV2Options",
                         "IProductAiDescriptionServiceV3",
                         "ProductAiDescriptionServiceV3",
                     })
            {
                Assert.DoesNotContain(code, retired,
                    $"the controller must not reference the retired type {retired}");
            }

            Assert.Contains(code, "ProductAiDescriptionOptions",
                "the controller reads the shared, neutral AI service options");
        });

        TestRunner.Test(Suite, "The controller never reads or logs a configuration value", () =>
        {
            var code = StripComments(File.ReadAllText(ControllerSourcePath));

            Assert.DoesNotContain(code, "InternalToken",
                "no controller reads or logs the internal token");
            Assert.DoesNotContain(code, "options.BaseUrl",
                "no controller reads or logs the base URL");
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
        TestRunner.Test(Suite, "The DI container can activate the controller", () =>
        {
            var services = new ServiceCollection();

            services.AddOptions();
            services.AddHttpClient<IProductAiDescriptionService, ProductAiDescriptionService>(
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

            // Controllers are discovered by the MVC framework in the
            // real host; they are registered explicitly here so the
            // container can be asked for them.
            services.AddScoped<AdminProductAiDescriptionController>();

            using var provider = services.BuildServiceProvider();

            var controller = provider.GetRequiredService<AdminProductAiDescriptionController>();
            Assert.NotNull(controller, "the controller activates from the container");

            var service = provider.GetRequiredService<IProductAiDescriptionService>();
            Assert.NotNull(service, "the service resolves from the container");
        });

        TestRunner.Test(Suite, "The service resolves with a completely empty configuration", () =>
        {
            var services = new ServiceCollection();
            services.AddOptions();
            services.AddHttpClient<IProductAiDescriptionService, ProductAiDescriptionService>();
            services.AddLogging();

            using var provider = services.BuildServiceProvider();

            var service = provider.GetRequiredService<IProductAiDescriptionService>();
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

        TestRunner.Test(Suite, "The endpoint reaches its feature-disabled handling without configuration", async () =>
        {
            var service = new FakeAiDescriptionService();
            var controller = new AdminProductAiDescriptionController(
                service,
                Options.Create(new ProductAiDescriptionOptions { Enabled = false }),
                NullLogger<AdminProductAiDescriptionController>.Instance);

            var result = await controller.GenerateDescription(new AdminAiGenerateDescriptionRequest
            {
                ProductName = "Aurora's Echo",
                SteamAppId = 440,
            });

            var status = Assert.NotNull(result as Microsoft.AspNetCore.Mvc.ObjectResult,
                "a status-coded result");
            Assert.Equal(503, status.StatusCode, "the feature-disabled status is returned");
            Assert.Equal(0, service.CallCount, "the upstream service must not be reached");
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

    /// <summary>The path to the AI controller source file.</summary>
    private static string ControllerSourcePath => FindSource("AdminProductAiDescriptionController.cs");

    /// <summary>
    /// Walks up from the test binary to find a controller source file.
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
