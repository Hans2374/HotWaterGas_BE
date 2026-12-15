using Microsoft.EntityFrameworkCore;
using Repos.Models;
using Services.DTOs;
using Services.Implementations;

namespace HotWaterGas_BE.Tests;

/// <summary>
/// Focused tests for the Developer/Publisher multi-value migration
/// (Phases 3B-3D).
/// </summary>
/// <remarks>
/// <para>
/// <b>Two tiers.</b> The contract tests are pure in-memory checks and always
/// run. The behaviour tests need a real PostgreSQL database, because the only
/// EF Core provider available to this project offline is Npgsql - there is no
/// in-memory or SQLite provider, and none may be installed.
/// </para>
/// <para>
/// <b>Opt-in and isolated.</b> The behaviour tests run only when
/// <c>HWG_RUN_DEV_PUB_DB_TESTS=1</c> is set, and only against an explicitly
/// supplied local connection string in
/// <c>HWG_DEV_PUB_TEST_CONNECTION</c>. Every behaviour test runs inside a
/// single transaction that is <b>always rolled back</b>, so no row is ever
/// committed and pre-existing data cannot be modified.
/// </para>
/// <para>
/// <b>Refuses production.</b> The connection string is rejected when its host
/// or database name looks like a deployed target, and rejected when it is not
/// a loopback host. The connection string is never printed.
/// </para>
/// </remarks>
public static class DeveloperPublisherMultiValueTests
{
    private const string ContractSuite = "DeveloperPublisher multi-value (contract)";
    private const string DbSuite = "DeveloperPublisher multi-value (local DB, rolled back)";

    /// <summary>The environment variable that opts the database tests in.</summary>
    public const string OptInVariable = "HWG_RUN_DEV_PUB_DB_TESTS";

    /// <summary>The environment variable that carries the local connection string.</summary>
    public const string ConnectionVariable = "HWG_DEV_PUB_TEST_CONNECTION";

    private static readonly string[] ProductionHostMarkers =
    {
        "neon.tech", "-neon.", "rds.amazonaws.com", "azure.com",
        "database.windows.com", "cloudsql", "onrender.com", "railway.app",
        "supabase.co", "supabase.com", "elephantsql.com",
    };

    private static readonly string[] ProductionDatabaseMarkers =
    {
        "production", "prod", "neondb",
    };

    public static void Register()
    {
        RegisterContracts();
        RegisterDatabaseBehaviour();
    }

    // ── Tier 1: contract tests, no database ──────────────────────────────────

    private static void RegisterContracts()
    {
        TestRunner.Test(ContractSuite, "The upsert request exposes optional DeveloperIds and PublisherIds", () =>
        {
            var request = new AdminProductUpsertRequest();

            Assert.Null(request.DeveloperIds, "an omitted selection must be null, not an empty list");
            Assert.Null(request.PublisherIds, "an omitted selection must be null, not an empty list");
        });

        TestRunner.Test(ContractSuite, "The upsert request still exposes the legacy scalar fields", () =>
        {
            var request = new AdminProductUpsertRequest
            {
                DeveloperId = Guid.NewGuid(),
                PublisherId = Guid.NewGuid(),
            };

            Assert.True(request.DeveloperId.HasValue, "the legacy developer scalar must remain settable");
            Assert.True(request.PublisherId.HasValue, "the legacy publisher scalar must remain settable");
            Assert.Null(request.DeveloperIds, "the collection stays null unless explicitly supplied");
        });

        TestRunner.Test(ContractSuite, "The admin detail response exposes empty ID collections by default", () =>
        {
            var detail = new AdminProductDetailResponse();

            Assert.NotNull(detail.DeveloperIds, "DeveloperIds must never be null");
            Assert.NotNull(detail.PublisherIds, "PublisherIds must never be null");
            Assert.Equal(0, detail.DeveloperIds.Count, "the default developer selection");
            Assert.Equal(0, detail.PublisherIds.Count, "the default publisher selection");
        });

        TestRunner.Test(ContractSuite, "The customer detail response exposes empty name collections by default", () =>
        {
            var detail = new ProductDetailResponse();

            Assert.NotNull(detail.Developers, "Developers must never be null");
            Assert.NotNull(detail.Publishers, "Publishers must never be null");
            Assert.Equal(string.Empty, detail.Developer, "the legacy developer scalar is retained");
            Assert.Equal(string.Empty, detail.Publisher, "the legacy publisher scalar is retained");
        });

        TestRunner.Test(ContractSuite, "The junction entities use composite keys without surrogate IDs", () =>
        {
            var link = new ProductDevelopers { ProductId = Guid.NewGuid(), DeveloperId = Guid.NewGuid() };
            var publish = new ProductPublishers { ProductId = Guid.NewGuid(), PublisherId = Guid.NewGuid() };

            Assert.True(link.ProductId != Guid.Empty && link.DeveloperId != Guid.Empty,
                "the developer link is identified by its two foreign keys");
            Assert.True(publish.ProductId != Guid.Empty && publish.PublisherId != Guid.Empty,
                "the publisher link is identified by its two foreign keys");
            Assert.Equal(typeof(Guid), typeof(ProductDevelopers).GetProperty("ProductId")!.PropertyType,
                "no surrogate key was introduced");
        });
    }

    // ── Tier 2: local database behaviour, always rolled back ─────────────────

    private static string? _dbConnectionString;

    private static void RegisterDatabaseBehaviour()
    {
        if (Environment.GetEnvironmentVariable(OptInVariable) != "1")
        {
            return;
        }

        var connectionString = Environment.GetEnvironmentVariable(ConnectionVariable);
        var refusal = ValidateTarget(connectionString, out var validated);

        if (refusal is not null)
        {
            Console.WriteLine($"[{DbSuite}] NOT RUN - {refusal}");
            TestRunner.Test(DbSuite, "The database target must be an explicit local development database", () =>
            {
                throw new AssertionException(refusal);
            });
            return;
        }

        _dbConnectionString = validated;

        DbTest("Create persists the selection and writes one junction row per association", VerifyCreateAsync);
        DbTest("Create stores the alphabetically-first entity in the legacy scalars", VerifyCreateAsync);
        DbTest("Create returns the selections ordered by name", VerifyCreateAsync);
        DbTest("Create rejects empty, Guid.Empty, duplicate and unknown selections", VerifyCreateValidationAsync);

        DbTest("Update replaces the full selection without duplicate junction rows", VerifyUpdateAsync);
        DbTest("An invalid update is rejected before associations are mutated", VerifyUpdateValidationLeavesAssociationsIntactAsync);

        DbTest("Admin detail returns every associated ID in name order", VerifyAdminDetailAsync);

        DbTest("The representative scalar does not depend on submitted order", VerifyLegacyScalarCompatibilityAsync);
        DbTest("A legacy scalar-only request creates exactly one association", VerifyLegacyScalarCompatibilityAsync);

        DbTest("Catalog filters match through the junction tables without duplicates", VerifyCatalogFiltersAsync);
        DbTest("The customer detail returns name arrays and keeps the legacy scalars", VerifyCatalogFiltersAsync);

        DbTest("Developer and publisher product counts read the junction tables", VerifyCountsAsync);
        DbTest("Deleting an attached developer is blocked", VerifyDeleteGuardsAsync);
        DbTest("The admin list subtitle still joins developer and publisher", VerifyAdminSubtitleAsync);
    }

    /// <summary>
    /// Rejects anything that is not an explicit local target. Never echoes the
    /// connection string.
    /// </summary>
    private static string? ValidateTarget(string? connectionString, out string? validated)
    {
        validated = null;

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return $"{ConnectionVariable} is not set.";
        }

        var builder = new Npgsql.NpgsqlConnectionStringBuilder(connectionString);
        var host = builder.Host ?? string.Empty;
        var database = builder.Database ?? string.Empty;

        foreach (var marker in ProductionHostMarkers)
        {
            if (host.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return $"refused: the host looks deployed ('{marker}').";
            }
        }

        foreach (var marker in ProductionDatabaseMarkers)
        {
            if (database.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return $"refused: the database name looks deployed ('{marker}').";
            }
        }

        var isLoopback = host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || host.Equals("::1", StringComparison.OrdinalIgnoreCase)
            || host.Equals("[::1]", StringComparison.OrdinalIgnoreCase);

        if (!isLoopback)
        {
            return "refused: the host is not loopback, so it is not a local development database.";
        }

        validated = connectionString;
        return null;
    }

    /// <summary>
    /// Registers one database test. The body runs inside a transaction that is
    /// always rolled back, after seeding isolated fixtures.
    /// </summary>
    private static void DbTest(
        string name,
        Func<HotWaterGasDBContext, Fixtures, CancellationToken, Task> body)
    {
        TestRunner.Test(DbSuite, name, async () =>
        {
            var options = new DbContextOptionsBuilder<HotWaterGasDBContext>()
                .UseNpgsql(_dbConnectionString)
                .Options;

            using var context = new HotWaterGasDBContext(options);
            await using var transaction = await context.Database.BeginTransactionAsync();

            try
            {
                // Pooled connections may carry a stale search path.
                await context.Database.ExecuteSqlRawAsync("SET search_path TO public;");
                var fixtures = await SeedAsync(context, CancellationToken.None);
                await body(context, fixtures, CancellationToken.None);
            }
            finally
            {
                // No row is ever committed.
                await transaction.RollbackAsync();
            }
        });
    }

    /// <summary>Isolated fixtures, all inside the rolled-back transaction.</summary>
    private sealed class Fixtures
    {
        public List<Developers> Developers { get; } = new();
        public List<Publishers> Publishers { get; } = new();
    }

    private static async Task<Fixtures> SeedAsync(HotWaterGasDBContext context, CancellationToken token)
    {
        var fixtures = new Fixtures();
        var now = DateTime.UtcNow;
        var stamp = Guid.NewGuid().ToString("N")[..10];

        // Names are deliberately not alphabetical by insertion order, so the
        // representative-scalar rule can be distinguished from "first added".
        var developerNames = new[] { "ZZ Phase3E Dev", "AA Phase3E Dev", "MM Phase3E Dev" };
        var publisherNames = new[] { "ZZ Phase3E Pub", "AA Phase3E Pub" };

        foreach (var name in developerNames)
        {
            var developer = new Developers
            {
                Id = Guid.NewGuid(),
                Name = name,
                Slug = $"{name.ToLowerInvariant().Replace(' ', '-')}-{stamp}",
                Description = "phase 3e fixture",
                LogoUrl = string.Empty,
                CreatedAt = now,
                UpdatedAt = now,
            };
            context.Developers.Add(developer);
            fixtures.Developers.Add(developer);
        }

        foreach (var name in publisherNames)
        {
            var publisher = new Publishers
            {
                Id = Guid.NewGuid(),
                Name = name,
                Slug = $"{name.ToLowerInvariant().Replace(' ', '-')}-{stamp}",
                Description = "phase 3e fixture",
                LogoUrl = string.Empty,
                CreatedAt = now,
                UpdatedAt = now,
            };
            context.Publishers.Add(publisher);
            fixtures.Publishers.Add(publisher);
        }

        await context.SaveChangesAsync(token);
        return fixtures;
    }

    private static AdminProductUpsertRequest Request(
        string name,
        IEnumerable<Guid>? developerIds,
        IEnumerable<Guid>? publisherIds,
        Guid? developerId = null,
        Guid? publisherId = null) => new()
        {
            Name = name,
            Slug = $"{name.ToLowerInvariant().Replace(' ', '-')}-{Guid.NewGuid():N}"[..40],
            Description = "phase 3e product",
            Price = 10m,
            DeveloperIds = developerIds?.ToList(),
            PublisherIds = publisherIds?.ToList(),
            DeveloperId = developerId,
            PublisherId = publisherId,
        };

    // ── Behaviour checks ────────────────────────────────────────────────────

    private static async Task VerifyCreateAsync(
        HotWaterGasDBContext context, Fixtures fixtures, CancellationToken token)
    {
        var service = new AdminProductService(context);

        var created = await service.CreateProductAsync(
            Request("Phase3E Create Multi",
                fixtures.Developers.Take(3).Select(d => d.Id),
                fixtures.Publishers.Take(2).Select(u => u.Id)),
            token);

        Assert.Equal(3, created.DeveloperIds.Count, "all three developers");
        Assert.Equal(2, created.PublisherIds.Count, "both publishers");

        var expectedDevelopers = fixtures.Developers
            .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .Select(d => d.Id)
            .ToList();

        Assert.Equal(
            string.Join(",", expectedDevelopers),
            string.Join(",", created.DeveloperIds),
            "developer IDs in name order");

        var junctionDevelopers = await context.ProductDevelopers
            .CountAsync(pd => pd.ProductId == created.Id, token);
        var junctionPublishers = await context.ProductPublishers
            .CountAsync(pp => pp.ProductId == created.Id, token);

        Assert.Equal(3, junctionDevelopers, "three ProductDevelopers rows");
        Assert.Equal(2, junctionPublishers, "two ProductPublishers rows");

        var stored = await context.Products.AsNoTracking().FirstAsync(p => p.Id == created.Id, token);

        var expectedDeveloper = fixtures.Developers
            .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).First().Id;
        var expectedPublisher = fixtures.Publishers
            .OrderBy(u => u.Name, StringComparer.OrdinalIgnoreCase).First().Id;

        Assert.Equal(expectedDeveloper, stored.DeveloperId, "the representative developer");
        Assert.Equal(expectedPublisher, stored.PublisherId, "the representative publisher");
    }

    private static async Task VerifyCreateValidationAsync(
        HotWaterGasDBContext context, Fixtures fixtures, CancellationToken token)
    {
        var service = new AdminProductService(context);
        var dev = fixtures.Developers[0].Id;
        var pub = fixtures.Publishers[0].Id;

        var emptyDeveloper = await Assert.ThrowsAsync<ApiException>(
            () => service.CreateProductAsync(
                Request("Phase3E Reject Empty Dev", Array.Empty<Guid>(), new[] { pub }), token),
            "an empty developer list is rejected");
        Assert.Equal(400, emptyDeveloper.StatusCode, "the empty developer status code");

        var emptyPublisher = await Assert.ThrowsAsync<ApiException>(
            () => service.CreateProductAsync(
                Request("Phase3E Reject Empty Pub", new[] { dev }, Array.Empty<Guid>()), token),
            "an empty publisher list is rejected");
        Assert.Equal(400, emptyPublisher.StatusCode, "the empty publisher status code");

        var emptyGuid = await Assert.ThrowsAsync<ApiException>(
            () => service.CreateProductAsync(
                Request("Phase3E Reject Empty Guid", new[] { Guid.Empty }, new[] { pub }), token),
            "Guid.Empty is rejected");
        Assert.Equal(400, emptyGuid.StatusCode, "the Guid.Empty status code");

        var duplicate = await Assert.ThrowsAsync<ApiException>(
            () => service.CreateProductAsync(
                Request("Phase3E Reject Dup", new[] { dev, dev }, new[] { pub }), token),
            "duplicates are rejected");
        Assert.Equal(400, duplicate.StatusCode, "the duplicate status code");

        var unknown = await Assert.ThrowsAsync<ApiException>(
            () => service.CreateProductAsync(
                Request("Phase3E Reject Unknown", new[] { Guid.NewGuid() }, new[] { pub }), token),
            "an unknown ID is rejected");
        Assert.Equal(400, unknown.StatusCode, "the unknown ID status code");
    }

    private static async Task VerifyUpdateAsync(
        HotWaterGasDBContext context, Fixtures fixtures, CancellationToken token)
    {
        var service = new AdminProductService(context);
        var first = fixtures.Developers[0].Id;
        var second = fixtures.Developers[1].Id;
        var third = fixtures.Developers[2].Id;
        var pubA = fixtures.Publishers[0].Id;
        var pubB = fixtures.Publishers[1].Id;

        var product = await service.CreateProductAsync(
            Request("Phase3E Update Product", new[] { first, second }, new[] { pubA }), token);

        // Remove one developer, keep one, add another; add a publisher.
        var updated = await service.UpdateProductAsync(
            product.Id,
            Request("Phase3E Update Product", new[] { second, third }, new[] { pubA, pubB }),
            token);

        Assert.Equal(2, updated.DeveloperIds.Count, "still two developers");
        Assert.Contains(updated.DeveloperIds, second, "the retained developer");
        Assert.Contains(updated.DeveloperIds, third, "the added developer");
        Assert.False(updated.DeveloperIds.Contains(first), "the removed developer is gone");
        Assert.Equal(2, updated.PublisherIds.Count, "both publishers");

        var rows = await context.ProductDevelopers.CountAsync(pd => pd.ProductId == product.Id, token);
        Assert.Equal(2, rows, "exactly one junction row per developer");
    }

    private static async Task VerifyUpdateValidationLeavesAssociationsIntactAsync(
        HotWaterGasDBContext context, Fixtures fixtures, CancellationToken token)
    {
        var service = new AdminProductService(context);
        var devA = fixtures.Developers[0].Id;
        var devB = fixtures.Developers[1].Id;
        var pub = fixtures.Publishers[0].Id;

        var product = await service.CreateProductAsync(
            Request("Phase3E Update Invalid", new[] { devA, devB }, new[] { pub }), token);

        await Assert.ThrowsAsync<ApiException>(
            () => service.UpdateProductAsync(
                product.Id,
                Request("Phase3E Update Invalid", new[] { devA, Guid.NewGuid() }, new[] { pub }),
                token),
            "an unknown ID is rejected");

        var after = await context.ProductDevelopers
            .Where(pd => pd.ProductId == product.Id)
            .Select(pd => pd.DeveloperId)
            .ToListAsync(token);

        Assert.Equal(2, after.Count, "the original two associations survive");
        Assert.Contains(after, devA, "the first original association");
        Assert.Contains(after, devB, "the second original association");
    }

    private static async Task VerifyAdminDetailAsync(
        HotWaterGasDBContext context, Fixtures fixtures, CancellationToken token)
    {
        var service = new AdminProductService(context);
        var product = await service.CreateProductAsync(
            Request("Phase3E Detail",
                fixtures.Developers.Take(3).Select(d => d.Id),
                fixtures.Publishers.Take(2).Select(u => u.Id)), token);

        var detail = Assert.NotNull(
            await service.GetProductByIdAsync(product.Id, token), "the product exists");

        Assert.Equal(3, detail.DeveloperIds.Count, "all developers");
        Assert.Equal(2, detail.PublisherIds.Count, "all publishers");

        var expected = fixtures.Developers
            .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .Select(d => d.Id);

        Assert.Equal(string.Join(",", expected), string.Join(",", detail.DeveloperIds),
            "deterministic name ordering");
    }

    private static async Task VerifyLegacyScalarCompatibilityAsync(
        HotWaterGasDBContext context, Fixtures fixtures, CancellationToken token)
    {
        var service = new AdminProductService(context);

        var forward = await service.CreateProductAsync(
            Request("Phase3E Legacy Forward",
                fixtures.Developers.Select(d => d.Id),
                fixtures.Publishers.Select(u => u.Id)), token);

        var reversed = await service.CreateProductAsync(
            Request("Phase3E Legacy Reversed",
                fixtures.Developers.Select(d => d.Id).Reverse(),
                fixtures.Publishers.Select(u => u.Id).Reverse()), token);

        var a = await context.Products.AsNoTracking().FirstAsync(p => p.Id == forward.Id, token);
        var b = await context.Products.AsNoTracking().FirstAsync(p => p.Id == reversed.Id, token);

        Assert.Equal(a.DeveloperId, b.DeveloperId, "the same developer scalar either way");
        Assert.Equal(a.PublisherId, b.PublisherId, "the same publisher scalar either way");

        var legacyOnly = await service.CreateProductAsync(
            Request("Phase3E Legacy Only", null, null,
                developerId: fixtures.Developers[1].Id,
                publisherId: fixtures.Publishers[1].Id), token);

        Assert.Equal(1, legacyOnly.DeveloperIds.Count, "one developer");
        Assert.Equal(1, legacyOnly.PublisherIds.Count, "one publisher");
        Assert.Contains(legacyOnly.DeveloperIds, fixtures.Developers[1].Id, "the requested developer");
        Assert.Contains(legacyOnly.PublisherIds, fixtures.Publishers[1].Id, "the requested publisher");
    }

    private static async Task VerifyCatalogFiltersAsync(
        HotWaterGasDBContext context, Fixtures fixtures, CancellationToken token)
    {
        var adminService = new AdminProductService(context);
        var catalog = new ProductCatalogService(context);

        var developerId = fixtures.Developers[0].Id;
        var publisherId = fixtures.Publishers[0].Id;

        var product = await adminService.CreateProductAsync(
            Request("Phase3E Catalog Filter", new[] { developerId }, new[] { publisherId }), token);

        var byDeveloper = await catalog.GetProductsAsync(
            new ProductCatalogQuery { DeveloperId = developerId, PageSize = 100 }, token);
        Assert.True(byDeveloper.Data.Any(p => p.Id == product.Id), "the product is found by developer");

        var byPublisher = await catalog.GetProductsAsync(
            new ProductCatalogQuery { PublisherId = publisherId, PageSize = 100 }, token);
        Assert.True(byPublisher.Data.Any(p => p.Id == product.Id), "the product is found by publisher");

        var combined = await catalog.GetProductsAsync(
            new ProductCatalogQuery
            {
                DeveloperId = developerId,
                PublisherId = publisherId,
                PageSize = 100,
            }, token);
        Assert.Equal(1, combined.Data.Count(p => p.Id == product.Id), "no duplicate rows from the joins");

        var detail = Assert.NotNull(
            await catalog.GetProductBySlugAsync(product.Slug, token), "the product exists by slug");

        Assert.Equal(1, detail.Developers.Count, "one developer name");
        Assert.Equal(fixtures.Developers[0].Name, detail.Developers[0], "the developer name");
        Assert.Equal(fixtures.Publishers[0].Name, detail.Publishers[0], "the publisher name");
        Assert.Equal(fixtures.Developers[0].Name, detail.Developer, "the legacy scalar is still returned");
    }

    private static async Task VerifyCountsAsync(
        HotWaterGasDBContext context, Fixtures fixtures, CancellationToken token)
    {
        var adminProduct = new AdminProductService(context);
        var adminDeveloper = new AdminDeveloperService(context);
        var adminPublisher = new AdminPublisherService(context);

        var developerId = fixtures.Developers[0].Id;
        var publisherId = fixtures.Publishers[0].Id;

        await adminProduct.CreateProductAsync(
            Request("Phase3E Count A", new[] { developerId }, new[] { publisherId }), token);

        var developers = await adminDeveloper.GetDevelopersAsync(
            new GetAdminDevelopersRequest { PageNumber = 1, PageSize = 100 }, token);
        Assert.True(developers.Items.First(d => d.Id == developerId).AttachedProductsCount >= 1,
            "at least the fixture product is counted for the developer");

        var publishers = await adminPublisher.GetPublishersAsync(
            new GetAdminPublishersRequest { PageNumber = 1, PageSize = 100 }, token);
        Assert.True(publishers.Items.First(u => u.Id == publisherId).AttachedProductsCount >= 1,
            "at least the fixture product is counted for the publisher");
    }

    private static async Task VerifyDeleteGuardsAsync(
        HotWaterGasDBContext context, Fixtures fixtures, CancellationToken token)
    {
        var adminProduct = new AdminProductService(context);
        var adminDeveloper = new AdminDeveloperService(context);

        var developerId = fixtures.Developers[1].Id;
        await adminProduct.CreateProductAsync(
            Request("Phase3E Guard", new[] { developerId }, new[] { fixtures.Publishers[0].Id }), token);

        var error = await Assert.ThrowsAsync<ApiException>(
            () => adminDeveloper.DeleteDeveloperAsync(developerId, token),
            "the guard rejects the delete");

        Assert.Equal(400, error.StatusCode, "the established status code");
    }

    private static async Task VerifyAdminSubtitleAsync(
        HotWaterGasDBContext context, Fixtures fixtures, CancellationToken token)
    {
        var adminProduct = new AdminProductService(context);

        var creator = await adminProduct.CreateProductAsync(
            Request("Phase3E Subtitle",
                new[] { fixtures.Developers[0].Id },
                new[] { fixtures.Publishers[0].Id }), token);

        var page = await adminProduct.GetFilteredProductsAsync(
            new AdminProductQueryRequest { Search = "Phase3E Subtitle", PageSize = 50 }, token);

        var item = page.Data.First(p => p.Id == creator.Id);
        Assert.Contains(item.Subtitle, " - ", "the established separator");
        Assert.Contains(item.Subtitle, fixtures.Developers[0].Name, "the developer name");
        Assert.Contains(item.Subtitle, fixtures.Publishers[0].Name, "the publisher name");
    }
}
