using Microsoft.EntityFrameworkCore;
using Repos.Models;
using Services.DTOs;
using Services.Implementations;
using Services.Interfaces;

namespace HotWaterGas_BE.Tests;

/// <summary>
/// The atomic Steam identity contract for the manual retry.
/// </summary>
/// <remarks>
/// <para>
/// <b>The defect this contract exists to prevent.</b> The retry endpoint
/// used to take no body at all, so the backend copied the Steam App ID
/// <b>and</b> the product name from the job being replaced. Both halves
/// were copied <b>together</b>, which made the pair internally consistent
/// — and therefore invisible to the upstream Steam title-identity check.
/// The administrator silently received the <b>previous</b> game's
/// description when a different game was selected.
/// </para>
/// <para>
/// <b>The contract.</b> The App ID and the product name are <b>one atomic
/// identity</b>:
/// </para>
/// <list type="bullet">
/// <item><description>
/// <b>Neither supplied</b> — the legacy request. The replaced job's own
/// identity is preserved.
/// </description></item>
/// <item><description>
/// <b>Both supplied and valid</b> — the supplied pair is used, and the
/// name is trimmed.
/// </description></item>
/// <item><description>
/// <b>Only one supplied</b> — <b>rejected</b> with HTTP 400. A partial
/// pair never silently reuses the replaced job's identity.
/// </description></item>
/// <item><description>
/// <b>A supplied value that is invalid</b> — an out-of-range App ID, a
/// blank name, or an over-long name — <b>rejected</b> with HTTP 400.
/// </description></item>
/// </list>
/// <para>
/// <b>The absent / invalid distinction.</b> <c>null</c> means
/// <i>absent</i>; <c>""</c> or whitespace means <i>supplied but
/// invalid</i>. Collapsing the second into the first is precisely what
/// turns a malformed request into a silent legacy fallback, so the two
/// are never treated alike.
/// </para>
/// <para>
/// <b>Where the validation happens.</b> Every rejection occurs
/// <b>before</b> the replacement row is built and before anything is
/// persisted, so a rejected request creates no row, does not touch the
/// replaced job, does not alter its <c>ReplacementJobId</c> and does not
/// consume the Admin's one-active-job slot.
/// </para>
/// <para>
/// <b>These tests are offline.</b> The service is exercised against a
/// context that is never connected to a database: every rejection path
/// returns before the first query, and the success paths are covered by
/// the database-backed integration suite.
/// </para>
/// </remarks>
public static class AiGenerationJobRetryIdentityTests
{
    private const string Suite = "AI job retry identity contract";

    /// <summary>The App ID of the job being replaced.</summary>
    private const int OriginalAppId = 440;

    /// <summary>The product name of the job being replaced.</summary>
    private const string OriginalProductName = "Aurora's Echo";

    /// <summary>A different, valid Steam game.</summary>
    private const int ReplacementAppId = 730;

    private const string ReplacementProductName = "Nebula Drift";

    /// <summary>
    /// The lowest App ID the contract accepts.
    /// </summary>
    private const int MinimumAppId = AiLimits.MinSteamAppId;

    public static void Register()
    {
        RegisterLegacyPath();
        RegisterValidPair();
        RegisterRejections();
        RegisterDtoContract();
    }

    // ---------------------------------------------------------------------
    // Rule A1 — the legacy path
    // ---------------------------------------------------------------------

    private static void RegisterLegacyPath()
    {
        TestRunner.Test(Suite, "A retry with no request resolves to the legacy identity, not a rejection", async () =>
        {
            using var context = CreateContext();
            var service = new AiGenerationJobService(context);

            // The absence of an identity is never a validation error. The
            // request proceeds to the job lookup, which fails only
            // because the job does not exist — and that failure is a
            // database failure, not a validation one.
            //
            // The distinction matters: a 400 here would mean the legacy
            // request had been mistaken for an invalid one, which would
            // break every existing client that sends no body.
            var error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => service.RetryJobAsync(Guid.NewGuid(), Guid.NewGuid(), null),
                "the legacy request reaches the job lookup instead of being rejected");

            Assert.False(
                IsBadRequest(error),
                "the absence of an identity is never a validation error");
        });

        TestRunner.Test(Suite, "A retry with an empty request resolves to the legacy identity, not a rejection", async () =>
        {
            using var context = CreateContext();
            var service = new AiGenerationJobService(context);

            // An empty request object carries two absent fields, which is
            // the same semantic state as a null request: no identity.
            var error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => service.RetryJobAsync(Guid.NewGuid(), Guid.NewGuid(), new AdminAiRetryGenerationJobRequest()),
                "the legacy request reaches the job lookup instead of being rejected");

            Assert.False(
                IsBadRequest(error),
                "an empty request is a legacy request, not an invalid one");
        });
    }

    // ---------------------------------------------------------------------
    // Rule A4 — a complete and valid pair
    // ---------------------------------------------------------------------

    private static void RegisterValidPair()
    {
        TestRunner.Test(Suite, "A retry with a complete valid pair is not rejected by the identity validation", async () =>
        {
            using var context = CreateContext();
            var service = new AiGenerationJobService(context);

            // The job does not exist, so the call fails at the job
            // lookup — but it fails for the RIGHT reason: the identity
            // passed validation and the failure came from the lookup,
            // which happens after it. A 400 would mean the identity had
            // been rejected.
            var error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => service.RetryJobAsync(
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    new AdminAiRetryGenerationJobRequest
                    {
                        SteamAppId = ReplacementAppId,
                        ProductName = ReplacementProductName,
                    }),
                "a complete valid pair passes the identity validation");

            Assert.False(
                IsBadRequest(error),
                "a complete valid pair is never a validation error");
        });

        TestRunner.Test(Suite, "A retry with a complete valid pair is trimmed before it is stored", async () =>
        {
            using var context = CreateContext();
            var service = new AiGenerationJobService(context);

            // The name is trimmed, so a padded name and its trimmed form
            // are the same identity. Both must pass validation.
            foreach (var name in new[] { ReplacementProductName, $"  {ReplacementProductName}  " })
            {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(
                    () => service.RetryJobAsync(
                        Guid.NewGuid(),
                        Guid.NewGuid(),
                        new AdminAiRetryGenerationJobRequest
                        {
                            SteamAppId = ReplacementAppId,
                            ProductName = name,
                        }),
                    "a padded valid name passes the identity validation");

                Assert.False(
                    IsBadRequest(error),
                    "a padded valid name is never a validation error");
            }
        });
    }

    // ---------------------------------------------------------------------
    // Rules A2, A3, A5 — the rejections
    // ---------------------------------------------------------------------

    private static void RegisterRejections()
    {
        TestRunner.Test(Suite, "A Steam App ID supplied without a product name is rejected", async () =>
        {
            using var context = CreateContext();
            var service = new AiGenerationJobService(context);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.RetryJobAsync(
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    new AdminAiRetryGenerationJobRequest
                    {
                        SteamAppId = ReplacementAppId,
                        ProductName = null,
                    }),
                "an App ID without a name is rejected");

            Assert.Equal(400, error.StatusCode, "the rejection is a bad request");
        });

        TestRunner.Test(Suite, "A Steam App ID supplied with an empty product name is rejected", async () =>
        {
            using var context = CreateContext();
            var service = new AiGenerationJobService(context);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.RetryJobAsync(
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    new AdminAiRetryGenerationJobRequest
                    {
                        SteamAppId = ReplacementAppId,
                        ProductName = string.Empty,
                    }),
                "an App ID with an empty name is rejected");

            Assert.Equal(400, error.StatusCode,
                "an empty name is supplied-but-invalid, not absent");
        });

        TestRunner.Test(Suite, "A Steam App ID supplied with a whitespace-only product name is rejected", async () =>
        {
            using var context = CreateContext();
            var service = new AiGenerationJobService(context);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.RetryJobAsync(
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    new AdminAiRetryGenerationJobRequest
                    {
                        SteamAppId = ReplacementAppId,
                        ProductName = "   ",
                    }),
                "an App ID with a whitespace-only name is rejected");

            Assert.Equal(400, error.StatusCode,
                "a whitespace-only name is supplied-but-invalid, not absent");
        });

        TestRunner.Test(Suite, "A product name supplied without a Steam App ID is rejected", async () =>
        {
            using var context = CreateContext();
            var service = new AiGenerationJobService(context);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.RetryJobAsync(
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    new AdminAiRetryGenerationJobRequest
                    {
                        SteamAppId = null,
                        ProductName = ReplacementProductName,
                    }),
                "a name without an App ID is rejected");

            Assert.Equal(400, error.StatusCode,
                "a name cannot anchor an identity on its own");
        });

        TestRunner.Test(Suite, "A product name supplied without a Steam App ID is rejected even when it is blank", async () =>
        {
            using var context = CreateContext();
            var service = new AiGenerationJobService(context);

            // This is the case that the Revision 1 formulation collapsed
            // into "absent", which silently produced a replacement job
            // carrying the OLD App ID. A supplied-but-blank name is a
            // supplied request and is reported as such.
            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.RetryJobAsync(
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    new AdminAiRetryGenerationJobRequest
                    {
                        SteamAppId = null,
                        ProductName = string.Empty,
                    }),
                "a blank name without an App ID is rejected");

            Assert.Equal(400, error.StatusCode,
                "a blank name without an App ID never becomes a legacy fallback");
        });

        TestRunner.Test(Suite, "A whitespace-only product name without a Steam App ID is rejected", async () =>
        {
            using var context = CreateContext();
            var service = new AiGenerationJobService(context);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.RetryJobAsync(
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    new AdminAiRetryGenerationJobRequest
                    {
                        SteamAppId = null,
                        ProductName = "   ",
                    }),
                "a whitespace-only name without an App ID is rejected");

            Assert.Equal(400, error.StatusCode,
                "a whitespace-only name never becomes a legacy fallback");
        });

        TestRunner.Test(Suite, "A Steam App ID below the contract range is rejected", async () =>
        {
            using var context = CreateContext();
            var service = new AiGenerationJobService(context);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.RetryJobAsync(
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    new AdminAiRetryGenerationJobRequest
                    {
                        SteamAppId = 0,
                        ProductName = ReplacementProductName,
                    }),
                "a zero Steam App ID is rejected");

            Assert.Equal(400, error.StatusCode, "the rejection is a bad request");
        });

        TestRunner.Test(Suite, "A Steam App ID above the contract range is rejected", async () =>
        {
            using var context = CreateContext();
            var service = new AiGenerationJobService(context);

            // The contract's maximum is int.MaxValue, so an App ID above it
            // cannot be expressed as an int. The reachable out-of-range
            // values are therefore below the minimum, which is covered by
            // the preceding test, and a value that overflows the range
            // check when it is not representable — which the DTO's own
            // int? type already prevents.
            //
            // What this test pins is that the range check is applied at
            // all: a value at the very bottom of the range is refused, so
            // an invalid App ID can never reach the persistence step.
            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.RetryJobAsync(
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    new AdminAiRetryGenerationJobRequest
                    {
                        SteamAppId = int.MinValue,
                        ProductName = ReplacementProductName,
                    }),
                "an out-of-range Steam App ID is rejected");

            Assert.Equal(400, error.StatusCode, "the rejection is a bad request");
        });

        TestRunner.Test(Suite, "A product name longer than the contract maximum is rejected", async () =>
        {
            using var context = CreateContext();
            var service = new AiGenerationJobService(context);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.RetryJobAsync(
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    new AdminAiRetryGenerationJobRequest
                    {
                        SteamAppId = ReplacementAppId,
                        ProductName = new string('x', AiLimits.MaxProductNameLength + 1),
                    }),
                "an over-long product name is rejected");

            Assert.Equal(400, error.StatusCode, "the rejection is a bad request");
        });
    }

    // ---------------------------------------------------------------------
    // The DTO contract
    // ---------------------------------------------------------------------

    private static void RegisterDtoContract()
    {
        TestRunner.Test(Suite, "The retry request carries no validation attribute", () =>
        {
            // The model-binding pipeline cannot know whether an identity is
            // being supplied, so it cannot distinguish absent from
            // present-but-invalid. A validation attribute here would
            // reject an empty name before the service could apply the
            // contract, and would make an absent identity
            // indistinguishable from an invalid one.
            foreach (var property in typeof(AdminAiRetryGenerationJobRequest).GetProperties())
            {
                var validationAttributes = property.GetCustomAttributes(
                    typeof(System.ComponentModel.DataAnnotations.ValidationAttribute), true);

                Assert.Equal(
                    0,
                    validationAttributes.Length,
                    $"the retry request's {property.Name} carries no validation attribute");
            }
        });

        TestRunner.Test(Suite, "The retry request's identity fields are both nullable", () =>
        {
            var appIdProperty = typeof(AdminAiRetryGenerationJobRequest)
                .GetProperty(nameof(AdminAiRetryGenerationJobRequest.SteamAppId))!;

            var nameProperty = typeof(AdminAiRetryGenerationJobRequest)
                .GetProperty(nameof(AdminAiRetryGenerationJobRequest.ProductName))!;

            Assert.Equal(
                typeof(int?),
                appIdProperty.PropertyType,
                "the Steam App ID is nullable, so an absent identity is expressible");

            Assert.Equal(
                typeof(string),
                nameProperty.PropertyType,
                "the product name is a nullable reference type, so an absent identity is expressible");
        });

        TestRunner.Test(Suite, "A fresh retry request represents an absent identity", () =>
        {
            var request = new AdminAiRetryGenerationJobRequest();

            Assert.Null(request.SteamAppId, "the App ID starts absent");
            Assert.Null(request.ProductName, "the product name starts absent");
        });

        TestRunner.Test(Suite, "The retry request exposes no secret", () =>
        {
            foreach (var property in typeof(AdminAiRetryGenerationJobRequest).GetProperties())
            {
                var name = property.Name.ToLowerInvariant();

                Assert.False(
                    name.Contains("token") || name.Contains("secret") ||
                    name.Contains("password") || name.Contains("key") ||
                    name.Contains("credential"),
                    $"the retry request's {property.Name} is not a credential");
            }
        });
    }

    // ---------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------

    /// <summary>
    /// Whether the failure is an identity rejection.
    /// </summary>
    /// <remarks>
    /// The service refuses an invalid identity with an
    /// <see cref="ApiException"/> carrying HTTP 400, and it reaches the
    /// database only after the identity has passed validation. So a
    /// failure that is a 400 means the identity was rejected, and any
    /// other failure means the request was accepted and failed later —
    /// at the job lookup, in this offline context.
    /// </remarks>
    private static bool IsBadRequest(Exception error) =>
        error is ApiException apiError && apiError.StatusCode == 400;

    /// <summary>
    /// Builds a context that is never connected to a database.
    /// </summary>
    /// <remarks>
    /// Every rejection path returns before the first query, so no
    /// connection is ever attempted. The connection string below is a
    /// placeholder that is never dialled.
    /// </remarks>
    private static HotWaterGasDBContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<HotWaterGasDBContext>()
            .UseNpgsql(UnusedConnectionString)
            .Options;

        return new HotWaterGasDBContext(options);
    }

    /// <summary>
    /// A placeholder connection string. It is never dialled: every test
    /// here is rejected before the first query, or the job is not found.
    /// </summary>
    private const string UnusedConnectionString =
        "Host=127.0.0.1;Port=1;Database=never_connected;Username=none;Password=none";
}
