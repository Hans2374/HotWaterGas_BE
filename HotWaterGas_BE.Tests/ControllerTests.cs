using System.Reflection;
using HotWaterGas_BE.Controllers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Repos.Models;
using Services.DTOs;
using Services.Implementations;

namespace HotWaterGas_BE.Tests;

/// <summary>
/// Tests for <see cref="AdminAiGenerationJobsController"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Scope and honesty about coverage.</b> These tests exercise the
/// controller's real code path against a recording fake of the job
/// service. No database is contacted — the fake never touches one — and
/// no HTTP request is made anywhere in this file.
/// </para>
/// <para>
/// The upstream service is <b>not</b> injected into the controller at all,
/// so the "no inline upstream call" property is proved structurally by
/// the constructor inspection rather than by a counter.
/// </para>
/// </remarks>
public static class ControllerTests
{
    private const string Suite = "Controller (AdminAiGenerationJobsController)";

    /// <summary>The owner the fake current-user service resolves.</summary>
    private static readonly Guid OwnerId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    /// <summary>A second Admin, used to prove owner isolation.</summary>
    private static readonly Guid OtherOwnerId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private static AdminAiGenerationJobsController CreateController(
        FakeAiGenerationJobService service,
        AiGenerationJobOptions? options = null,
        Guid? ownerId = null)
    {
        var jobOptions = options ?? EnabledJobOptions();

        // The effective switch is the conjunction of the master switch and
        // the job switch, so an "enabled" controller needs both.
        SetMasterSwitch(jobOptions, masterEnabled: true);

        return new AdminAiGenerationJobsController(
            service,
            new FakeCurrentUserService(ownerId ?? OwnerId),
            Options.Create(jobOptions),
            NullLogger<AdminAiGenerationJobsController>.Instance);
    }

    private static AiGenerationJobOptions EnabledJobOptions() => new()
    {
        Enabled = true,
    };

    public static void Register()
    {
        RegisterRouteAndAuthorization();
        RegisterCreate();
        RegisterActiveJobs();
        RegisterGetJob();
        RegisterSaveDraft();
        RegisterDiscardDraft();
        RegisterCancel();
        RegisterRetry();
        RegisterOwnership();
    }

    // ── Routes and authorization ─────────────────────────────────────────

    private static void RegisterRouteAndAuthorization()
    {
        TestRunner.Test(Suite, "The controller is routed under api/admin/ai-generation-jobs", () =>
        {
            var controllerRoute = typeof(AdminAiGenerationJobsController)
                .GetCustomAttributes<RouteAttribute>().Single();

            Assert.Equal("api/admin/ai-generation-jobs", controllerRoute.Template,
                "the route prefix");
        });

        TestRunner.Test(Suite, "The controller requires the Admin role", () =>
        {
            var authorize = typeof(AdminAiGenerationJobsController)
                .GetCustomAttributes<AuthorizeAttribute>().SingleOrDefault();

            Assert.NotNull(authorize, "the controller carries [Authorize]");
            Assert.Equal("Admin", authorize!.Roles, "the required role");
        });

        TestRunner.Test(Suite, "All seven routes exist with the specified methods and templates", () =>
        {
            var routes = CollectRoutes();

            var expected = new (string Method, string Template)[]
            {
                ("POST", string.Empty),
                ("GET", "active"),
                ("GET", "{id:guid}"),
                ("PUT", "{id:guid}/draft"),
                ("DELETE", "{id:guid}/draft"),
                ("POST", "{id:guid}/cancel"),
                ("POST", "{id:guid}/retry"),
            };

            Assert.Equal(expected.Length, routes.Count,
                "exactly seven routes, found: " + string.Join(", ", routes.Select(r => $"{r.Method} {r.Template}")));

            foreach (var (method, template) in expected)
            {
                Assert.True(
                    routes.Contains((method, template)),
                    $"the {method} {template} route exists");
            }
        });

        TestRunner.Test(Suite, "Every action keeps the controller's Admin role", () =>
        {
            var actions = typeof(AdminAiGenerationJobsController)
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(m => m.GetCustomAttributes<HttpMethodAttribute>().Any())
                .ToList();

            Assert.Equal(7, actions.Count, "seven action methods");

            foreach (var action in actions)
            {
                var actionLevel = action.GetCustomAttributes<AuthorizeAttribute>().SingleOrDefault();

                Assert.True(
                    actionLevel is null
                    || string.IsNullOrWhiteSpace(actionLevel.Roles)
                    || actionLevel.Roles == "Admin",
                    $"{action.Name} either has no role override or keeps the Admin role");
            }
        });

        TestRunner.Test(Suite, "The controller injects no upstream-calling service", () =>
        {
            var constructor = typeof(AdminAiGenerationJobsController)
                .GetConstructors().Single();

            var parameterTypeNames = constructor.GetParameters()
                .Select(p => p.ParameterType.Name)
                .ToList();

            // The upstream generator performs the actual generation. The
            // job controller must never hold one, or an HTTP request could
            // call the upstream inline.
            Assert.False(
                parameterTypeNames.Any(t => t.Contains("DescriptionGenerator", StringComparison.Ordinal)
                                            || t.Contains("DescriptionService", StringComparison.Ordinal)
                                            || t.Contains("SteamSearchService", StringComparison.Ordinal)),
                "the controller must not inject an upstream-calling service: "
                + string.Join(", ", parameterTypeNames));

            // It must never take a product service either: the job
            // controller never touches products.
            Assert.False(
                parameterTypeNames.Any(t => t.Contains("ProductService", StringComparison.Ordinal)),
                "the controller must not inject a product service: "
                + string.Join(", ", parameterTypeNames));
        });

        TestRunner.Test(Suite, "The controller has no database dependency", () =>
        {
            var constructor = typeof(AdminAiGenerationJobsController)
                .GetConstructors().Single();

            var parameterTypeNames = constructor.GetParameters()
                .Select(p => p.ParameterType.Name)
                .ToList();

            Assert.False(
                parameterTypeNames.Any(t => t.Contains("DbContext", StringComparison.OrdinalIgnoreCase)),
                "the controller reaches the database only through the job service");
        });

        TestRunner.Test(Suite, "The Steam search route is unchanged", () =>
        {
            var searchRoutes = typeof(AdminProductSteamSearchController)
                .GetMethods()
                .SelectMany(m => m.GetCustomAttributes<HttpPostAttribute>())
                .Select(a => a.Template)
                .ToHashSet();

            Assert.True(searchRoutes.Contains("search-steam-games"),
                "the Steam search endpoint keeps its route");

            var controllerRoute = typeof(AdminProductSteamSearchController)
                .GetCustomAttributes<RouteAttribute>().Single();

            Assert.Equal("api/admin/products", controllerRoute.Template,
                "the Steam search controller keeps its route prefix");
        });
    }

    // ── Create ───────────────────────────────────────────────────────────

    private static void RegisterCreate()
    {
        TestRunner.Test(Suite, "Create returns 201 with the job DTO", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service);

            var job = FakeAiGenerationJobService.NewJob(OwnerId);
            service.JobToCreate = job;

            var result = await controller.CreateJob(new AdminAiCreateGenerationJobRequest
            {
                ProductName = "Aurora's Echo",
                SteamAppId = 440,
            });

            var created = Assert.NotNull(result as CreatedAtActionResult, "a 201 result");
            Assert.Equal(201, created.StatusCode, "the status code");

            var body = Assert.NotNull(created.Value as AiGenerationJobResponse, "the job DTO");
            Assert.Equal(job.Id, body.Id, "the job id");
            Assert.Equal("Aurora's Echo", body.ProductName, "the product name");
            Assert.Equal(440, body.SteamAppId, "the Steam App ID");
            Assert.Equal(AiGenerationJobStatuses.Queued, body.Status, "the status");
        });

        TestRunner.Test(Suite, "Create is scoped to the authenticated owner", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service);

            await controller.CreateJob(new AdminAiCreateGenerationJobRequest
            {
                ProductName = "Aurora's Echo",
                SteamAppId = 440,
            });

            Assert.Equal(1, service.OwnerIds.Count, "the owner was resolved once");
            Assert.Equal(OwnerId, service.OwnerIds[0], "the owner is the authenticated Admin");
        });

        TestRunner.Test(Suite, "Create returns 503 when the effective switch is off", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service, new AiGenerationJobOptions
            {
                Enabled = false,
            });

            var result = await controller.CreateJob(new AdminAiCreateGenerationJobRequest
            {
                ProductName = "Aurora's Echo",
                SteamAppId = 440,
            });

            var status = Assert.NotNull(result as ObjectResult, "a status-coded result");
            Assert.Equal(503, status.StatusCode, "the status code");
            Assert.Equal(0, service.OwnerIds.Count, "no job service call may be made");
        });

        TestRunner.Test(Suite, "Create returns 503 when the master switch is off", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service, new AiGenerationJobOptions
            {
                Enabled = true,
            });

            // The master switch is off. The job switch alone cannot enable
            // job creation.
            var controllerWithMasterOff = new AdminAiGenerationJobsController(
                service,
                new FakeCurrentUserService(OwnerId),
                Options.Create(BuildJobOptions(masterEnabled: false, jobEnabled: true)),
                NullLogger<AdminAiGenerationJobsController>.Instance);

            var result = await controllerWithMasterOff.CreateJob(new AdminAiCreateGenerationJobRequest
            {
                ProductName = "Aurora's Echo",
                SteamAppId = 440,
            });

            var status = Assert.NotNull(result as ObjectResult, "a status-coded result");
            Assert.Equal(503, status.StatusCode, "the master switch cannot be overridden");
            Assert.Equal(0, service.OwnerIds.Count, "no job service call may be made");
        });

        TestRunner.Test(Suite, "A null create request is rejected", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service);

            var result = await controller.CreateJob(null!);

            var badRequest = Assert.NotNull(result as BadRequestObjectResult, "a 400 result");
            Assert.Equal(400, badRequest.StatusCode, "the status code");
            Assert.Equal(0, service.OwnerIds.Count, "no job service call may be made");
        });

        TestRunner.Test(Suite, "The create request reaches the service unchanged", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service);

            var request = new AdminAiCreateGenerationJobRequest
            {
                ProductName = "Aurora's Echo",
                SteamAppId = 440,
                OperationType = AiGenerationJobOperationTypes.Edit,
                ProductId = Guid.NewGuid(),
            };

            await controller.CreateJob(request);

            Assert.Equal(1, service.CreateRequests.Count, "the service was called once");
            Assert.Equal("Aurora's Echo", service.CreateRequests[0].ProductName, "the product name");
            Assert.Equal(440, service.CreateRequests[0].SteamAppId, "the Steam App ID");
            Assert.Equal(AiGenerationJobOperationTypes.Edit, service.CreateRequests[0].OperationType,
                "the operation type");
            Assert.Equal(request.ProductId, service.CreateRequests[0].ProductId, "the product id");
        });
    }

    // ── Active jobs ──────────────────────────────────────────────────────

    private static void RegisterActiveJobs()
    {
        TestRunner.Test(Suite, "The active endpoint returns 200 with the active job and the recent jobs", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service);

            var active = FakeAiGenerationJobService.NewJob(OwnerId, AiGenerationJobStatuses.Processing);
            var recent = FakeAiGenerationJobService.NewJob(OwnerId, AiGenerationJobStatuses.Completed);

            service.ActiveJobToReturn = active;
            service.RecentJobsToReturn.Add(recent);

            var result = await controller.GetActiveJobs();

            var ok = Assert.NotNull(result as OkObjectResult, "a 200 result");
            var body = Assert.NotNull(ok.Value as AdminAiGenerationJobListResponse, "the list response");

            Assert.NotNull(body.ActiveJob, "the active job is returned");
            Assert.Equal(active.Id, body.ActiveJob!.Id, "the active job id");
            Assert.Equal(1, body.Jobs.Count, "the recent jobs are returned");
            Assert.Equal(recent.Id, body.Jobs[0].Id, "the recent job id");
        });

        TestRunner.Test(Suite, "The active endpoint returns a null active job when there is none", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service);

            var result = await controller.GetActiveJobs();

            var ok = Assert.NotNull(result as OkObjectResult, "a 200 result");
            var body = Assert.NotNull(ok.Value as AdminAiGenerationJobListResponse, "the list response");

            Assert.True(body.ActiveJob is null, "there is no active job");
            Assert.Equal(0, body.Jobs.Count, "there are no recent jobs");
        });

        TestRunner.Test(Suite, "The active endpoint is scoped to the owner", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service);

            await controller.GetActiveJobs();

            Assert.Equal(1, service.OwnerIds.Count, "the owner was resolved once");
            Assert.Equal(OwnerId, service.OwnerIds[0], "the owner is the authenticated Admin");
        });

        TestRunner.Test(Suite, "The active endpoint stays available when job processing is disabled", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service, new AiGenerationJobOptions
            {
                Enabled = false,
            });

            var result = await controller.GetActiveJobs();

            var ok = Assert.NotNull(result as OkObjectResult, "a 200 result");
            Assert.NotNull(ok, "an existing job can always be inspected");
        });
    }

    // ── Get one job ──────────────────────────────────────────────────────

    private static void RegisterGetJob()
    {
        TestRunner.Test(Suite, "Get by id returns 200 with the job DTO", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service);

            var job = FakeAiGenerationJobService.NewJob(OwnerId, AiGenerationJobStatuses.Completed);
            job.EditedDraft = "Bản nháp.";
            service.JobToGet = job;

            var result = await controller.GetJob(job.Id);

            var ok = Assert.NotNull(result as OkObjectResult, "a 200 result");
            var body = Assert.NotNull(ok.Value as AiGenerationJobResponse, "the job DTO");

            Assert.Equal(job.Id, body.Id, "the job id");
            Assert.Equal("Bản nháp.", body.EditedDraft, "the persisted draft");
        });

        TestRunner.Test(Suite, "Get by id returns 404 when the job is absent or not owned", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service);

            // The service returns null for BOTH "does not exist" and
            // "belongs to another Admin" — the controller must report the
            // same 404 for both.
            service.JobToGet = null;

            var result = await controller.GetJob(Guid.NewGuid());

            var notFound = Assert.NotNull(result as NotFoundObjectResult, "a 404 result");
            Assert.Equal(404, notFound.StatusCode, "the status code");
        });

        TestRunner.Test(Suite, "Get by id is owner-scoped", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service);

            var jobId = Guid.NewGuid();
            await controller.GetJob(jobId);

            Assert.Equal(1, service.OwnerIds.Count, "the owner was resolved once");
            Assert.Equal(OwnerId, service.OwnerIds[0], "the owner predicate is applied");
            Assert.Equal(jobId, service.JobIds[0], "the job id was forwarded");
        });

        TestRunner.Test(Suite, "Get by id stays available when job processing is disabled", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service, new AiGenerationJobOptions
            {
                Enabled = false,
            });

            var job = FakeAiGenerationJobService.NewJob(OwnerId);
            service.JobToGet = job;

            var result = await controller.GetJob(job.Id);

            var ok = Assert.NotNull(result as OkObjectResult, "a 200 result");
            Assert.NotNull(ok, "an existing job can always be inspected");
        });
    }

    // ── Save draft ───────────────────────────────────────────────────────

    private static void RegisterSaveDraft()
    {
        TestRunner.Test(Suite, "Save draft returns 200 with the updated job", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service);

            var job = FakeAiGenerationJobService.NewJob(OwnerId, AiGenerationJobStatuses.Completed);
            job.EditedDraft = "Bản nháp đã sửa.";
            service.JobToSaveDraft = job;

            var result = await controller.SaveDraft(job.Id, new AdminAiUpdateGenerationJobDraftRequest
            {
                EditedDraft = "Bản nháp đã sửa.",
            });

            var ok = Assert.NotNull(result as OkObjectResult, "a 200 result");
            var body = Assert.NotNull(ok.Value as AiGenerationJobResponse, "the job DTO");

            Assert.Equal("Bản nháp đã sửa.", body.EditedDraft, "the persisted draft");
            Assert.Equal(1, service.Drafts.Count, "the draft was forwarded");
            Assert.Equal("Bản nháp đã sửa.", service.Drafts[0], "the draft text");
        });

        TestRunner.Test(Suite, "Save draft returns 409 when the job is not eligible", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service);

            var job = FakeAiGenerationJobService.NewJob(OwnerId, AiGenerationJobStatuses.Failed);
            service.JobToSaveDraft = null;
            service.JobToGet = job;

            var result = await controller.SaveDraft(job.Id, new AdminAiUpdateGenerationJobDraftRequest
            {
                EditedDraft = "Bản nháp.",
            });

            var conflict = Assert.NotNull(result as ConflictObjectResult, "a 409 result");
            Assert.Equal(409, conflict.StatusCode, "the status code");
        });

        TestRunner.Test(Suite, "Save draft returns 404 when the job is absent or not owned", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service);

            service.JobToSaveDraft = null;
            service.JobToGet = null;

            var result = await controller.SaveDraft(Guid.NewGuid(), new AdminAiUpdateGenerationJobDraftRequest
            {
                EditedDraft = "Bản nháp.",
            });

            var notFound = Assert.NotNull(result as NotFoundObjectResult, "a 404 result");
            Assert.Equal(404, notFound.StatusCode, "the status code");
        });

        TestRunner.Test(Suite, "Save draft is owner-scoped", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service);

            var job = FakeAiGenerationJobService.NewJob(OwnerId, AiGenerationJobStatuses.Completed);
            service.JobToSaveDraft = job;

            await controller.SaveDraft(job.Id, new AdminAiUpdateGenerationJobDraftRequest
            {
                EditedDraft = "Bản nháp.",
            });

            Assert.Equal(OwnerId, service.OwnerIds[0], "the owner predicate is applied");
        });

        TestRunner.Test(Suite, "Save draft stays available when job processing is disabled", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service, new AiGenerationJobOptions
            {
                Enabled = false,
            });

            var job = FakeAiGenerationJobService.NewJob(OwnerId, AiGenerationJobStatuses.Completed);
            service.JobToSaveDraft = job;

            var result = await controller.SaveDraft(job.Id, new AdminAiUpdateGenerationJobDraftRequest
            {
                EditedDraft = "Bản nháp.",
            });

            var ok = Assert.NotNull(result as OkObjectResult, "a 200 result");
            Assert.NotNull(ok, "an existing draft can always be edited");
        });
    }

    // ── Cancel ───────────────────────────────────────────────────────────

    private static void RegisterCancel()
    {
        TestRunner.Test(Suite, "Cancelling a queued job returns 200 and reports it as already cancelled", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service);

            var job = FakeAiGenerationJobService.NewJob(OwnerId, AiGenerationJobStatuses.Cancelled);
            service.CancellationToReturn = (job, true);

            var result = await controller.CancelJob(job.Id);

            var ok = Assert.NotNull(result as OkObjectResult, "a 200 result");
            var body = Assert.NotNull(ok.Value as AdminAiCancelGenerationJobResponse, "the response");

            Assert.True(body.AlreadyCancelled, "the job is already terminal cancelled");
            Assert.Equal(AiGenerationJobStatuses.Cancelled, body.Status, "the status");
        });

        TestRunner.Test(Suite, "Cancelling a processing job returns 202 and reports the request", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service);

            var job = FakeAiGenerationJobService.NewJob(OwnerId, AiGenerationJobStatuses.Processing);
            job.CancelRequested = true;
            service.CancellationToReturn = (job, false);

            var result = await controller.CancelJob(job.Id);

            var accepted = Assert.NotNull(result as AcceptedResult, "a 202 result");
            Assert.Equal(202, accepted.StatusCode, "the status code");

            var body = Assert.NotNull(accepted.Value as AdminAiCancelGenerationJobResponse, "the response");
            Assert.False(body.AlreadyCancelled, "the job is not terminal yet");
            Assert.True(body.CancelRequested, "the request was recorded");
        });

        TestRunner.Test(Suite, "Cancelling a non-cancellable job returns 409", async () =>
        {
            var service = new FakeAiGenerationJobService
            {
                ExceptionToThrow = new ApiException(409, "The job is not cancellable because it is Completed."),
            };
            var controller = CreateController(service);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => controller.CancelJob(Guid.NewGuid()),
                "the service's conflict propagates");

            Assert.Equal(409, error.StatusCode, "the status code");
        });

        TestRunner.Test(Suite, "Cancelling is owner-scoped", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service);

            var job = FakeAiGenerationJobService.NewJob(OwnerId);
            service.CancellationToReturn = (job, true);

            await controller.CancelJob(job.Id);

            Assert.Equal(OwnerId, service.OwnerIds[0], "the owner predicate is applied");
        });

        TestRunner.Test(Suite, "The retention window comes from the bounded job options", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service, new AiGenerationJobOptions
            {
                Enabled = true,
                RetentionHours = 48,
            });

            var job = FakeAiGenerationJobService.NewJob(OwnerId);
            service.CancellationToReturn = (job, true);

            await controller.CancelJob(job.Id);

            Assert.Equal(1, service.Retentions.Count, "the retention was forwarded");
            Assert.Equal(TimeSpan.FromHours(48), service.Retentions[0], "the retention window");
        });

        TestRunner.Test(Suite, "An out-of-range retention is clamped before it reaches the service", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service, new AiGenerationJobOptions
            {
                Enabled = true,
                RetentionHours = -5,
            });

            var job = FakeAiGenerationJobService.NewJob(OwnerId);
            service.CancellationToReturn = (job, true);

            await controller.CancelJob(job.Id);

            Assert.Equal(
                TimeSpan.FromHours(AiGenerationJobOptions.DefaultRetentionHours),
                service.Retentions[0],
                "a negative retention falls back to the default");
        });

        TestRunner.Test(Suite, "Cancellation stays available when job processing is disabled", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service, new AiGenerationJobOptions
            {
                Enabled = false,
            });

            var job = FakeAiGenerationJobService.NewJob(OwnerId);
            service.CancellationToReturn = (job, true);

            var result = await controller.CancelJob(job.Id);

            var ok = Assert.NotNull(result as OkObjectResult, "a 200 result");
            Assert.NotNull(ok, "an existing job can always be cancelled");
        });
    }

    // ── Retry ────────────────────────────────────────────────────────────

    private static void RegisterRetry()
    {
        TestRunner.Test(Suite, "Retry returns 201 with the NEW job DTO", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service);

            var original = FakeAiGenerationJobService.NewJob(OwnerId, AiGenerationJobStatuses.Failed);
            var replacement = FakeAiGenerationJobService.NewJob(OwnerId);
            replacement.ReplacementJobId = original.Id;

            service.JobToRetry = replacement;

            var result = await controller.RetryJob(original.Id);

            var created = Assert.NotNull(result as CreatedAtActionResult, "a 201 result");
            Assert.Equal(201, created.StatusCode, "the status code");

            var body = Assert.NotNull(created.Value as AiGenerationJobResponse, "the job DTO");
            Assert.Equal(replacement.Id, body.Id, "the NEW job id");
            Assert.Equal(original.Id, body.ReplacementJobId, "the new job points back at the old one");
            Assert.NotEqual(original.Id, body.Id, "the old job is not reused");
        });

        TestRunner.Test(Suite, "Retry returns 503 when the effective switch is off", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service, new AiGenerationJobOptions
            {
                Enabled = false,
            });

            var result = await controller.RetryJob(Guid.NewGuid());

            var status = Assert.NotNull(result as ObjectResult, "a status-coded result");
            Assert.Equal(503, status.StatusCode, "the status code");
            Assert.Equal(0, service.OwnerIds.Count, "no job service call may be made");
        });

        TestRunner.Test(Suite, "Retry returns 503 when the master switch is off", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = new AdminAiGenerationJobsController(
                service,
                new FakeCurrentUserService(OwnerId),
                Options.Create(BuildJobOptions(masterEnabled: false, jobEnabled: true)),
                NullLogger<AdminAiGenerationJobsController>.Instance);

            var result = await controller.RetryJob(Guid.NewGuid());

            var status = Assert.NotNull(result as ObjectResult, "a status-coded result");
            Assert.Equal(503, status.StatusCode, "the master switch cannot be overridden");
        });

        TestRunner.Test(Suite, "Retrying a non-terminal job returns 409", async () =>
        {
            var service = new FakeAiGenerationJobService
            {
                ExceptionToThrow = new ApiException(409, "The job cannot be retried because it is Queued."),
            };
            var controller = CreateController(service);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => controller.RetryJob(Guid.NewGuid()),
                "the service's conflict propagates");

            Assert.Equal(409, error.StatusCode, "the status code");
        });

        TestRunner.Test(Suite, "Retry is owner-scoped", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service);

            var original = FakeAiGenerationJobService.NewJob(OwnerId, AiGenerationJobStatuses.Failed);
            service.JobToRetry = FakeAiGenerationJobService.NewJob(OwnerId);

            await controller.RetryJob(original.Id);

            Assert.Equal(OwnerId, service.OwnerIds[0], "the owner predicate is applied");
            Assert.Equal(original.Id, service.JobIds[0], "the job id was forwarded");
        });

        TestRunner.Test(Suite, "Retry forwards the supplied Steam identity to the service", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service);

            var original = FakeAiGenerationJobService.NewJob(OwnerId, AiGenerationJobStatuses.Failed);
            service.JobToRetry = FakeAiGenerationJobService.NewJob(OwnerId);

            var request = new AdminAiRetryGenerationJobRequest
            {
                SteamAppId = 730,
                ProductName = "Nebula Drift",
            };

            await controller.RetryJob(original.Id, request);

            Assert.Equal(1, service.RetryRequests.Count, "the retry request is forwarded exactly once");

            var forwarded = Assert.NotNull(service.RetryRequests[0], "the identity is forwarded");
            Assert.Equal(730, forwarded!.SteamAppId, "the Steam App ID is forwarded");
            Assert.Equal("Nebula Drift", forwarded.ProductName, "the product name is forwarded");
        });

        TestRunner.Test(Suite, "Retry forwards an absent identity as no identity at all", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service);

            var original = FakeAiGenerationJobService.NewJob(OwnerId, AiGenerationJobStatuses.Failed);
            service.JobToRetry = FakeAiGenerationJobService.NewJob(OwnerId);

            await controller.RetryJob(original.Id);

            Assert.Equal(1, service.RetryRequests.Count, "the retry request is forwarded exactly once");

            // A body-less request arrives at the controller as no request
            // at all, and it is forwarded that way. The service reads a
            // null request as "no identity was supplied", which is the
            // legacy contract.
            Assert.Null(service.RetryRequests[0],
                "a body-less request carries no identity at all");
        });

        TestRunner.Test(Suite, "Retry forwards a partial identity to the service unchanged", async () =>
        {
            // The controller does NOT validate the identity itself. It
            // forwards what it received, and the service applies the
            // atomic contract. Keeping the decision in one place is what
            // guarantees the two sides can never disagree.
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service);

            var original = FakeAiGenerationJobService.NewJob(OwnerId, AiGenerationJobStatuses.Failed);
            service.JobToRetry = FakeAiGenerationJobService.NewJob(OwnerId);

            await controller.RetryJob(original.Id, new AdminAiRetryGenerationJobRequest
            {
                SteamAppId = null,
                ProductName = "Nebula Drift",
            });

            var forwarded = Assert.NotNull(service.RetryRequests[0], "the partial identity is forwarded");

            Assert.Null(forwarded!.SteamAppId, "the missing Steam App ID is forwarded as absent");
            Assert.Equal("Nebula Drift", forwarded.ProductName, "the supplied product name is forwarded");
        });

        TestRunner.Test(Suite, "The retry endpoint's body parameter is optional and empty-body-tolerant", () =>
        {
            // The endpoint accepts a body-less POST. The per-parameter
            // EmptyBodyBehavior.Allow is what makes that possible under
            // [ApiController], whose default is EmptyBodyBehavior.Disallow.
            // This test pins the attribute so a future refactor cannot
            // silently remove it and break every body-less legacy client.
            var method = typeof(AdminAiGenerationJobsController)
                .GetMethod(nameof(AdminAiGenerationJobsController.RetryJob))!;

            var parameter = method.GetParameters()
                .First(p => p.ParameterType == typeof(AdminAiRetryGenerationJobRequest));

            Assert.True(parameter.IsOptional, "the body parameter is optional");

            var fromBody = parameter.GetCustomAttributes(
                typeof(FromBodyAttribute), true)
                .Cast<FromBodyAttribute>()
                .SingleOrDefault();

            Assert.NotNull(fromBody, "the body parameter is bound from the body");

            Assert.Equal(
                EmptyBodyBehavior.Allow,
                fromBody!.EmptyBodyBehavior,
                "an empty body is tolerated, so a body-less legacy request still reaches the controller");
        });
    }

    // ── Discard draft ────────────────────────────────────────────────────

    private static void RegisterDiscardDraft()
    {
        TestRunner.Test(Suite, "Discard draft returns 200 with the job after the content was cleared", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service);

            var job = FakeAiGenerationJobService.NewJob(OwnerId, AiGenerationJobStatuses.Completed);
            job.EditedDraft = "Bản nháp đã sửa.";
            service.JobToDiscardDraft = job;

            var result = await controller.DiscardDraft(job.Id);

            var ok = Assert.NotNull(result as OkObjectResult, "a 200 result");
            var body = Assert.NotNull(ok.Value as AiGenerationJobResponse, "the job DTO");

            Assert.Equal(job.Id, body.Id, "the job id is unchanged");
            Assert.Equal(AiGenerationJobStatuses.Completed, body.Status, "the status is unchanged");
            Assert.Equal(1, service.Discards.Count, "the discard was forwarded");
            Assert.Equal(job.Id, service.Discards[0], "the job id was forwarded");
        });

        TestRunner.Test(Suite, "Discard draft returns 404 when the job is absent or not owned", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service);

            service.JobToDiscardDraft = null;
            service.JobToGet = null;

            var result = await controller.DiscardDraft(Guid.NewGuid());

            var notFound = Assert.NotNull(result as NotFoundObjectResult, "a 404 result");
            Assert.Equal(404, notFound.StatusCode, "the status code");
        });

        TestRunner.Test(Suite, "Discard draft returns 409 when the job is not eligible", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service);

            var job = FakeAiGenerationJobService.NewJob(OwnerId, AiGenerationJobStatuses.Failed);
            service.JobToDiscardDraft = null;
            service.JobToGet = job;

            var result = await controller.DiscardDraft(job.Id);

            var conflict = Assert.NotNull(result as ConflictObjectResult, "a 409 result");
            Assert.Equal(409, conflict.StatusCode, "the status code");
        });

        TestRunner.Test(Suite, "Discard draft is owner-scoped", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service);

            var job = FakeAiGenerationJobService.NewJob(OwnerId, AiGenerationJobStatuses.Completed);
            service.JobToDiscardDraft = job;

            await controller.DiscardDraft(job.Id);

            Assert.Equal(OwnerId, service.OwnerIds[0], "the owner predicate is applied");
            Assert.Equal(job.Id, service.JobIds[0], "the job id was forwarded");
        });

        TestRunner.Test(Suite, "Discard draft stays available when job processing is disabled", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service, new AiGenerationJobOptions
            {
                Enabled = false,
            });

            var job = FakeAiGenerationJobService.NewJob(OwnerId, AiGenerationJobStatuses.Completed);
            service.JobToDiscardDraft = job;

            var result = await controller.DiscardDraft(job.Id);

            var ok = Assert.NotNull(result as OkObjectResult, "a 200 result");
            Assert.NotNull(ok, "an existing draft can always be discarded");
        });

        TestRunner.Test(Suite, "A repeated discard is safe", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service);

            var job = FakeAiGenerationJobService.NewJob(OwnerId, AiGenerationJobStatuses.Completed);
            service.JobToDiscardDraft = job;

            var first = await controller.DiscardDraft(job.Id);
            var second = await controller.DiscardDraft(job.Id);

            Assert.NotNull(first as OkObjectResult, "the first discard succeeds");
            Assert.NotNull(second as OkObjectResult, "the second discard also succeeds");
            Assert.Equal(2, service.Discards.Count, "both requests were forwarded");
        });
    }

    // ── Ownership ────────────────────────────────────────────────────────

    private static void RegisterOwnership()
    {
        TestRunner.Test(Suite, "Every data operation passes the authenticated owner id", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = CreateController(service, ownerId: OtherOwnerId);

            var job = FakeAiGenerationJobService.NewJob(OtherOwnerId);
            service.JobToGet = job;
            service.JobToSaveDraft = job;
            service.JobToDiscardDraft = job;
            service.CancellationToReturn = (job, true);
            service.JobToRetry = job;

            await controller.CreateJob(new AdminAiCreateGenerationJobRequest
            {
                ProductName = "Aurora's Echo",
                SteamAppId = 440,
            });
            await controller.GetActiveJobs();
            await controller.GetJob(job.Id);
            await controller.SaveDraft(job.Id, new AdminAiUpdateGenerationJobDraftRequest
            {
                EditedDraft = "Bản nháp.",
            });
            await controller.DiscardDraft(job.Id);
            await controller.CancelJob(job.Id);
            await controller.RetryJob(job.Id);

            Assert.Equal(7, service.OwnerIds.Count, "every operation was owner-scoped");
            Assert.True(
                service.OwnerIds.All(o => o == OtherOwnerId),
                "every operation carried the authenticated owner id");
        });

        TestRunner.Test(Suite, "An unresolvable identity returns 401", async () =>
        {
            var service = new FakeAiGenerationJobService();
            var controller = new AdminAiGenerationJobsController(
                service,
                new FakeCurrentUserService(),
                Options.Create(BuildJobOptions(masterEnabled: true, jobEnabled: true)),
                NullLogger<AdminAiGenerationJobsController>.Instance);

            var result = await controller.GetActiveJobs();

            var unauthorized = Assert.NotNull(result as UnauthorizedObjectResult, "a 401 result");
            Assert.Equal(401, unauthorized.StatusCode, "the status code");
            Assert.Equal(0, service.OwnerIds.Count, "no job service call may be made");
        });
    }

    // ── Helpers ──────────────────────────────────────────────────────────

    /// <summary>
    /// Collects every route the controller publishes, as
    /// (method, template) pairs.
    /// </summary>
    private static List<(string Method, string Template)> CollectRoutes()
    {
        var routes = new List<(string, string)>();

        foreach (var method in typeof(AdminAiGenerationJobsController)
                     .GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            foreach (var attribute in method.GetCustomAttributes<HttpMethodAttribute>())
            {
                routes.Add((attribute.HttpMethods.First(), attribute.Template ?? string.Empty));
            }
        }

        return routes;
    }

    /// <summary>
    /// Builds job options with the master switch set explicitly.
    /// </summary>
    private static AiGenerationJobOptions BuildJobOptions(bool masterEnabled, bool jobEnabled)
    {
        var options = new AiGenerationJobOptions
        {
            Enabled = jobEnabled,
        };

        SetMasterSwitch(options, masterEnabled);

        return options;
    }

    /// <summary>
    /// Sets the master switch on the options object.
    /// </summary>
    /// <remarks>
    /// The property is deliberately non-public: in production it is
    /// populated only by <c>AiGenerationJobOptionsSetup</c>, from the
    /// shared master options. The test sets it through reflection so the
    /// conjunction can be exercised without the DI container — and so the
    /// production guarantee that the master value is not publicly
    /// settable is not weakened by the test.
    /// </remarks>
    private static void SetMasterSwitch(AiGenerationJobOptions options, bool masterEnabled)
    {
        var property = typeof(AiGenerationJobOptions)
            .GetProperty("MasterServiceEnabled", BindingFlags.NonPublic | BindingFlags.Instance);

        Assert.NotNull(property, "the master switch is carried on the options type");
        property!.SetValue(options, masterEnabled);
    }
}
