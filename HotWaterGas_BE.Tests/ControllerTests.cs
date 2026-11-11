using System.Reflection;
using HotWaterGas_BE.Controllers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Services.DTOs;
using Services.Implementations;

namespace HotWaterGas_BE.Tests;

/// <summary>
/// Tests for <see cref="AdminProductAiDescriptionController"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Scope and honesty about coverage.</b> These tests exercise the
/// controller's real code path. The controller has <b>no</b>
/// database dependency at all, so there is no provider-less context to
/// trip over: the controller simply cannot write, and the structural
/// assertions below prove it.
/// </para>
/// <para>
/// No database is contacted and no HTTP request is made anywhere in this
/// file. The upstream is a recording fake.
/// </para>
/// </remarks>
public static class ControllerTests
{
    private const string Suite = "Controller (AdminProductAiDescriptionController)";

    private static AdminProductAiDescriptionController CreateController(
        FakeAiDescriptionService service,
        ProductAiDescriptionOptions options) =>
        new(service,
            Options.Create(options),
            NullLogger<AdminProductAiDescriptionController>.Instance);

    private static ProductAiDescriptionOptions EnabledOptions() => new()
    {
        Enabled = true,
        BaseUrl = "http://python.test",
        InternalToken = "synthetic-internal-token-for-tests",
        TimeoutSeconds = 30,
    };

    public static void Register()
    {
        RegisterRouteAndAuthorization();
        RegisterDisabledShortCircuit();
        RegisterValidationGating();
        RegisterUpstreamMapping();
        RegisterNoPersistence();
    }

    private static void RegisterRouteAndAuthorization()
    {
        TestRunner.Test(Suite, "The canonical action is an HTTP POST named generate-description", () =>
        {
            var method = typeof(AdminProductAiDescriptionController)
                .GetMethod("GenerateDescription");

            Assert.NotNull(method, "the canonical action exists");

            var route = method!.GetCustomAttributes<HttpPostAttribute>().SingleOrDefault();
            Assert.NotNull(route, "the canonical action is an [HttpPost]");
            Assert.Equal("generate-description", route!.Template, "the route template");

            var controllerRoute = typeof(AdminProductAiDescriptionController)
                .GetCustomAttributes<RouteAttribute>().Single();
            Assert.Equal("api/admin/products", controllerRoute.Template, "the controller route");

            Assert.Equal(
                "api/admin/products/generate-description",
                $"{controllerRoute.Template}/{route.Template}",
                "the full route");
        });

        TestRunner.Test(Suite, "The legacy route is a compatibility alias for the same handler", () =>
        {
            var method = typeof(AdminProductAiDescriptionController)
                .GetMethod("GenerateDescriptionLegacy");

            Assert.NotNull(method, "the legacy alias action exists");

            var route = method!.GetCustomAttributes<HttpPostAttribute>().SingleOrDefault();
            Assert.NotNull(route, "the legacy alias is an [HttpPost]");
            Assert.Equal("generate-description-v3", route!.Template, "the legacy route template");

            // The alias must be excluded from the published contract, so
            // the OpenAPI document advertises only the canonical route.
            var explorer = method.GetCustomAttributes<ApiExplorerSettingsAttribute>().SingleOrDefault();
            Assert.NotNull(explorer, "the legacy alias carries [ApiExplorerSettings]");
            Assert.True(explorer!.IgnoreApi,
                "the legacy alias is excluded from the published contract");

            // The canonical action must remain documented.
            var canonical = typeof(AdminProductAiDescriptionController)
                .GetMethod("GenerateDescription")!;
            var canonicalExplorer = canonical.GetCustomAttributes<ApiExplorerSettingsAttribute>().SingleOrDefault();
            Assert.True(
                canonicalExplorer is null || !canonicalExplorer.IgnoreApi,
                "the canonical route stays in the published contract");
        });

        TestRunner.Test(Suite, "The controller requires the Admin role", () =>
        {
            var authorize = typeof(AdminProductAiDescriptionController)
                .GetCustomAttributes<AuthorizeAttribute>().SingleOrDefault();

            Assert.NotNull(authorize, "the controller carries [Authorize]");
            Assert.Equal("Admin", authorize!.Roles, "the required role");
        });

        TestRunner.Test(Suite, "The canonical action does not weaken the controller's authorization", () =>
        {
            var method = typeof(AdminProductAiDescriptionController)
                .GetMethod("GenerateDescription")!;

            var actionLevel = method.GetCustomAttributes<AuthorizeAttribute>().SingleOrDefault();

            Assert.True(
                actionLevel is null
                || string.IsNullOrWhiteSpace(actionLevel.Roles)
                || actionLevel.Roles == "Admin",
                "the action either has no role override or keeps the Admin role");
        });

        TestRunner.Test(Suite, "The legacy alias does not weaken the controller's authorization", () =>
        {
            var method = typeof(AdminProductAiDescriptionController)
                .GetMethod("GenerateDescriptionLegacy")!;

            var actionLevel = method.GetCustomAttributes<AuthorizeAttribute>().SingleOrDefault();

            Assert.True(
                actionLevel is null
                || string.IsNullOrWhiteSpace(actionLevel.Roles)
                || actionLevel.Roles == "Admin",
                "the alias either has no role override or keeps the Admin role");
        });

        TestRunner.Test(Suite, "The canonical action declares its response types", () =>
        {
            var method = typeof(AdminProductAiDescriptionController)
                .GetMethod("GenerateDescription")!;

            var statuses = method.GetCustomAttributes<ProducesResponseTypeAttribute>()
                .Select(a => a.StatusCode)
                .ToHashSet();

            foreach (var expected in new[]
                     {
                         200, 400, 401, 403, 404, 409, 413, 500, 502, 503, 504,
                     })
            {
                Assert.True(statuses.Contains(expected),
                    $"the declared response types include {expected}");
            }
        });

        TestRunner.Test(Suite, "The route does not collide with the Steam Search route", () =>
        {
            var aiRoutes = typeof(AdminProductAiDescriptionController)
                .GetMethods()
                .SelectMany(m => m.GetCustomAttributes<HttpPostAttribute>())
                .Select(a => a.Template)
                .ToHashSet();

            var steamRoutes = typeof(AdminProductSteamSearchController)
                .GetMethods()
                .SelectMany(m => m.GetCustomAttributes<HttpPostAttribute>())
                .Select(a => a.Template)
                .ToHashSet();

            Assert.Equal(0, aiRoutes.Intersect(steamRoutes).Count(),
                "the two controllers must not claim the same action route");
        });

        TestRunner.Test(Suite, "No retired version-specific AI controller remains", () =>
        {
            // The v1 and v2 controllers were retired together with their
            // Python endpoints. This pins their absence structurally.
            var assembly = typeof(AdminProductAiDescriptionController).Assembly;

            var retired = assembly
                .GetTypes()
                .Where(t => t.Name.Contains("ControllerV1") || t.Name.Contains("ControllerV2"))
                .Select(t => t.FullName)
                .ToList();

            Assert.Equal(0, retired.Count,
                "no version-suffixed AI controller may remain: " + string.Join(", ", retired));
        });
    }

    private static void RegisterDisabledShortCircuit()
    {
        TestRunner.Test(Suite, "A disabled feature returns 503 without reaching the upstream", async () =>
        {
            var service = new FakeAiDescriptionService();
            var controller = CreateController(service, new ProductAiDescriptionOptions
            {
                Enabled = false,
            });

            var result = await controller.GenerateDescription(new AdminAiGenerateDescriptionRequest
            {
                ProductName = "Aurora's Echo",
                SteamAppId = 440,
            });

            var status = Assert.NotNull(result as ObjectResult, "a status-coded result");
            Assert.Equal(503, status.StatusCode, "the status code");
            Assert.Equal(0, service.CallCount, "the upstream service must not be reached");
        });

        TestRunner.Test(Suite, "The disabled response leaks no configuration detail", async () =>
        {
            var service = new FakeAiDescriptionService();
            var controller = CreateController(service, new ProductAiDescriptionOptions
            {
                Enabled = false,
            });

            var result = await controller.GenerateDescription(new AdminAiGenerateDescriptionRequest
            {
                ProductName = "Aurora's Echo",
                SteamAppId = 440,
            });

            var status = Assert.NotNull(result as ObjectResult, "a status-coded result");
            var body = status.Value?.ToString() ?? string.Empty;

            Assert.Contains(body, "disabled", "the response says the feature is disabled");
            Assert.DoesNotContain(body, "http://", "no configuration detail is exposed");
            Assert.DoesNotContain(body, "python.test", "no upstream host is exposed");
            Assert.DoesNotContain(body, "InternalToken", "no configuration key is exposed");
        });
    }

    private static void RegisterValidationGating()
    {
        TestRunner.Test(Suite, "A null request is rejected", async () =>
        {
            var service = new FakeAiDescriptionService();
            var controller = CreateController(service, EnabledOptions());

            var result = await controller.GenerateDescription(null!);

            var badRequest = Assert.NotNull(result as BadRequestObjectResult, "a 400 result");
            Assert.Equal(400, badRequest.StatusCode, "the status code");
            Assert.Equal(0, service.CallCount, "the upstream service must not be reached");
        });

        TestRunner.Test(Suite, "A blank product name is rejected", async () =>
        {
            var service = new FakeAiDescriptionService();
            var controller = CreateController(service, EnabledOptions());

            var result = await controller.GenerateDescription(new AdminAiGenerateDescriptionRequest
            {
                ProductName = "   ",
                SteamAppId = 440,
            });

            var badRequest = Assert.NotNull(result as BadRequestObjectResult, "a 400 result");
            Assert.Equal(400, badRequest.StatusCode, "the status code");
            Assert.Equal(0, service.CallCount, "the upstream service must not be reached");
        });

        TestRunner.Test(Suite, "A missing Steam App ID is rejected", async () =>
        {
            // The path needs an App ID: without one there is no English
            // Steam source to translate, and the App ID is never inferred
            // from the product name.
            var service = new FakeAiDescriptionService();
            var controller = CreateController(service, EnabledOptions());

            var result = await controller.GenerateDescription(new AdminAiGenerateDescriptionRequest
            {
                ProductName = "Aurora's Echo",
            });

            var badRequest = Assert.NotNull(result as BadRequestObjectResult, "a 400 result");
            Assert.Equal(400, badRequest.StatusCode, "the status code");
            Assert.Equal(0, service.CallCount, "the upstream service must not be reached");
        });

        TestRunner.Test(Suite, "An out-of-range Steam App ID is rejected", async () =>
        {
            var service = new FakeAiDescriptionService();
            var controller = CreateController(service, EnabledOptions());

            var result = await controller.GenerateDescription(new AdminAiGenerateDescriptionRequest
            {
                ProductName = "Aurora's Echo",
                SteamAppId = 0,
            });

            var badRequest = Assert.NotNull(result as BadRequestObjectResult, "a 400 result");
            Assert.Equal(400, badRequest.StatusCode, "the status code");
            Assert.Equal(0, service.CallCount, "the upstream service must not be reached");
        });
    }

    private static void RegisterUpstreamMapping()
    {
        TestRunner.Test(Suite, "The legacy alias behaves exactly like the canonical action", async () =>
        {
            // The compatibility alias is a thin delegation: it must produce
            // the same response and forward the same payload. If it ever
            // drifted, a frontend on the legacy route and one on the
            // canonical route would see different contracts.
            var canonicalService = new FakeAiDescriptionService
            {
                Response = new AiDescriptionTranslationResponse
                {
                    SchemaVersion = "3",
                    Description = new AiTranslatedDescriptionDto
                    {
                        Text = "Mo ta.",
                        Language = "vi",
                        WordCount = 2,
                        Verification = new AiVerificationDto { Status = AiStatuses.Unverified },
                    },
                },
            };

            var legacyService = new FakeAiDescriptionService
            {
                Response = canonicalService.Response,
            };

            var canonicalController = CreateController(canonicalService, EnabledOptions());
            var legacyController = CreateController(legacyService, EnabledOptions());

            var canonical = await canonicalController.GenerateDescription(new AdminAiGenerateDescriptionRequest
            {
                ProductName = "Aurora's Echo",
                SteamAppId = 440,
            });

            var legacy = await legacyController.GenerateDescriptionLegacy(new AdminAiGenerateDescriptionRequest
            {
                ProductName = "Aurora's Echo",
                SteamAppId = 440,
            });

            var canonicalOk = Assert.NotNull(canonical as OkObjectResult, "a 200 canonical result");
            var legacyOk = Assert.NotNull(legacy as OkObjectResult, "a 200 legacy result");

            Assert.Equal(
                canonicalOk.Value?.GetType(),
                legacyOk.Value?.GetType(),
                "both routes return the same response type");

            Assert.Equal(1, canonicalService.CallCount, "the canonical route reached the service");
            Assert.Equal(1, legacyService.CallCount, "the legacy route reached the service");

            Assert.Equal(
                canonicalService.Requests[0].ProductName,
                legacyService.Requests[0].ProductName,
                "both routes forward the same product name");
            Assert.Equal(
                canonicalService.Requests[0].SteamAppId,
                legacyService.Requests[0].SteamAppId,
                "both routes forward the same Steam App ID");
        });

        TestRunner.Test(Suite, "A valid request is forwarded with the trimmed name and the App ID", async () =>
        {
            var service = new FakeAiDescriptionService();
            var controller = CreateController(service, EnabledOptions());

            await controller.GenerateDescription(new AdminAiGenerateDescriptionRequest
            {
                ProductName = "  Aurora's Echo  ",
                SteamAppId = 440,
            });

            Assert.Equal(1, service.CallCount, "the upstream service was reached");
            Assert.Equal("Aurora's Echo", service.Requests[0].ProductName, "the product name is trimmed");
            Assert.Equal(440, service.Requests[0].SteamAppId, "the asserted Steam App ID is forwarded");
        });

        TestRunner.Test(Suite, "The whole payload is returned to the admin", async () =>
        {
            var service = new FakeAiDescriptionService
            {
                Response = new AiDescriptionTranslationResponse
                {
                    SchemaVersion = "3",
                    Description = new AiTranslatedDescriptionDto
                    {
                        Text = "Mo ta.",
                        Language = "vi",
                        WordCount = 2,
                        WithinTargetRange = false,
                        Verification = new AiVerificationDto { Status = AiStatuses.Unverified },
                    },
                    DescriptionSource = new AiDescriptionSourceDto
                    {
                        SourceTokenCount = 310,
                        SourceSufficient = false,
                        MinSourceTokens = 350,
                    },
                    Warnings = new List<AiWarningDto>
                    {
                        new()
                        {
                            Code = AiWarningCodes.TranslationBelowTarget,
                            Severity = AiStatuses.SeverityInfo,
                            Message = "m",
                            FieldPath = "description",
                        },
                    },
                },
            };

            var controller = CreateController(service, EnabledOptions());

            var result = await controller.GenerateDescription(new AdminAiGenerateDescriptionRequest
            {
                ProductName = "Aurora's Echo",
                SteamAppId = 440,
            });

            var ok = Assert.NotNull(result as OkObjectResult, "a 200 result");
            var response = Assert.NotNull(
                ok.Value as AiDescriptionTranslationResponse, "the response");

            Assert.Equal("3", response.SchemaVersion, "the schema version");
            Assert.Equal("Mo ta.", response.Description.Text, "the translated text");
            Assert.Equal(AiStatuses.Unverified, response.Description.Verification.Status,
                "the description stays unverified");
            Assert.Equal(310, response.DescriptionSource.SourceTokenCount, "the source token count");
            Assert.Equal(1, response.Warnings.Count, "the warnings");
        });

        TestRunner.Test(Suite, "An upstream failure is not converted into a successful response", async () =>
        {
            var service = new FakeAiDescriptionService
            {
                ExceptionToThrow = new ApiException(409, AiErrorMessages.UpstreamIdentityMismatch),
            };

            var controller = CreateController(service, EnabledOptions());

            var error = await Assert.ThrowsAsync<ApiException>(
                () => controller.GenerateDescription(new AdminAiGenerateDescriptionRequest
                {
                    ProductName = "Aurora's Echo",
                    SteamAppId = 440,
                }),
                "the upstream error propagates");

            Assert.Equal(409, error.StatusCode, "the actionable status is preserved");
            Assert.Equal(AiErrorMessages.UpstreamIdentityMismatch, error.Message, "the message");
        });

        TestRunner.Test(Suite, "The caller's cancellation token reaches the service", async () =>
        {
            var service = new FakeAiDescriptionService();
            var controller = CreateController(service, EnabledOptions());

            using var cts = new CancellationTokenSource();
            await controller.GenerateDescription(
                new AdminAiGenerateDescriptionRequest
                {
                    ProductName = "Aurora's Echo",
                    SteamAppId = 440,
                },
                cts.Token);

            Assert.Equal(cts.Token, service.LastCancellationToken,
                "the caller's token is forwarded, not replaced");
        });
    }

    private static void RegisterNoPersistence()
    {
        TestRunner.Test(Suite, "The controller never writes to the database", () =>
        {
            var source = File.ReadAllText(ControllerSourcePath);

            Assert.DoesNotContain(source, "SaveChanges",
                "the controller must never save");
            Assert.DoesNotContain(source, "_dbContext.Add",
                "the controller must never add entities");
            Assert.DoesNotContain(source, "_dbContext.Update",
                "the controller must never update entities");
            Assert.DoesNotContain(source, "_dbContext.Remove",
                "the controller must never remove entities");
            Assert.DoesNotContain(source, "DbContext",
                "the controller must not depend on the database at all");
        });

        TestRunner.Test(Suite, "The controller has no database dependency in its constructor", () =>
        {
            var constructor = typeof(AdminProductAiDescriptionController)
                .GetConstructors()
                .Single();

            var parameterTypes = constructor.GetParameters()
                .Select(p => p.ParameterType.Name)
                .ToList();

            Assert.False(
                parameterTypes.Any(t => t.Contains("DbContext", StringComparison.OrdinalIgnoreCase)),
                "the controller is a pure HTTP orchestrator");
        });

        TestRunner.Test(Suite, "The service has no database dependency", () =>
        {
            var constructor = typeof(ProductAiDescriptionService)
                .GetConstructors()
                .Single();

            var parameterTypes = constructor.GetParameters()
                .Select(p => p.ParameterType.Name)
                .ToList();

            Assert.False(
                parameterTypes.Any(t => t.Contains("DbContext", StringComparison.OrdinalIgnoreCase)),
                "the service is a pure HTTP transport client");
            Assert.Contains(parameterTypes, "HttpClient", "it takes the typed HttpClient");
        });

        TestRunner.Test(Suite, "The Steam App ID is not persisted anywhere", () =>
        {
            // The App ID is a transient input to the translation. It is
            // forwarded upstream and then dropped: it has no field in any
            // persisted entity and no repository call.
            var source = File.ReadAllText(ControllerSourcePath);

            Assert.DoesNotContain(source, "IProductRepository",
                "the controller takes no product repository");
            Assert.DoesNotContain(source, "IProductService",
                "the controller takes no product service");
        });
    }

    /// <summary>
    /// The path to the controller source file, used for the
    /// structural (source-level) assertions above.
    /// </summary>
    private static string ControllerSourcePath
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);

            while (directory is not null)
            {
                var candidate = Path.Combine(
                    directory.FullName, "HotWaterGas_BE", "Controllers", "AdminProductAiDescriptionController.cs");
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                directory = directory.Parent;
            }

            throw new FileNotFoundException(
                "Could not locate AdminProductAiDescriptionController.cs from " + AppContext.BaseDirectory);
        }
    }
}
