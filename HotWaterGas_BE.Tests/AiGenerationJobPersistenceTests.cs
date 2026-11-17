using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Repos.Models;
using Services.DTOs;
using Services.Implementations;
using Services.Interfaces;

namespace HotWaterGas_BE.Tests;

/// <summary>
/// Offline tests for the S1 persistence layer: the
/// <c>AiGenerationJobs</c> entity, its EF Core configuration, the
/// migration's DDL, and the job service's contract.
/// </summary>
/// <remarks>
/// <para>
/// <b>No database is contacted.</b> The EF model is built in memory
/// (the model is a pure function of the configuration, and building it
/// opens no connection), and the migration DDL is inspected by reading the
/// generated files. The service tests exercise the paths that fail before
/// a query is issued, plus the pure validation rules.
/// </para>
/// <para>
/// The behavioural checks that genuinely require PostgreSQL â€” the
/// filtered unique index, the conditional updates, the jsonb round trip â€”
/// belong to the opt-in integration suite and are explicitly out of scope
/// here.
/// </para>
/// </remarks>
public static class AiGenerationJobPersistenceTests
{
    private const string Suite = "AI generation jobs (S1 persistence)";

    /// <summary>
    /// A connection string that is never dialled. The EF model is built
    /// without connecting, and any accidental query fails fast rather
    /// than touching a real database.
    /// </summary>
    private const string UnusedConnectionString =
        "Host=127.0.0.1;Port=1;Database=never_connected;Username=none;Password=none";

    /// <summary>The 22 mapped columns of the job entity.</summary>
    private static readonly string[] ExpectedColumns =
    {
        "Id", "UserId", "OperationType", "SteamAppId", "ProductId", "ProductName",
        "Status", "Stage", "ProgressMessage", "AttemptCount", "CancelRequested",
        "CreatedAt", "StartedAt", "UpdatedAt", "CompletedAt", "NextAttemptAt",
        "ExpiresAt", "ErrorCode", "ErrorMessage", "Result", "EditedDraft",
        "ReplacementJobId",
    };

    public static void Register()
    {
        RegisterEntityShape();
        RegisterModelConfiguration();
        RegisterMigrationDdl();
        RegisterServiceContract();
        RegisterDtoContract();
    }

    // ---------------------------------------------------------------------
    // The entity
    // ---------------------------------------------------------------------

    private static void RegisterEntityShape()
    {
        TestRunner.Test(Suite, "The entity maps exactly the 22 approved columns", () =>
        {
            var properties = typeof(AiGenerationJobs)
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Select(p => p.Name)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();

            // Navigation properties are excluded by name.
            var navigations = new[] { "User", "Product", "ReplacementJob", "ReplacementJobs" };
            var scalarNames = properties
                .Where(n => !navigations.Contains(n))
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();

            var expected = ExpectedColumns.OrderBy(n => n, StringComparer.Ordinal).ToList();

            Assert.Equal(
                string.Join(", ", expected),
                string.Join(", ", scalarNames),
                "the entity's scalar properties are exactly the approved 22 columns");
        });

        TestRunner.Test(Suite, "The property types match the approved mapping", () =>
        {
            Assert.Equal(typeof(Guid), typeof(AiGenerationJobs).GetProperty("Id")!.PropertyType, "Id is a Guid");
            Assert.Equal(typeof(Guid), typeof(AiGenerationJobs).GetProperty("UserId")!.PropertyType, "UserId is a Guid");
            Assert.Equal(typeof(string), typeof(AiGenerationJobs).GetProperty("OperationType")!.PropertyType, "OperationType is a string");
            Assert.Equal(typeof(int), typeof(AiGenerationJobs).GetProperty("SteamAppId")!.PropertyType, "SteamAppId is an int");
            Assert.Equal(typeof(Guid?), typeof(AiGenerationJobs).GetProperty("ProductId")!.PropertyType, "ProductId is a nullable Guid");
            Assert.Equal(typeof(string), typeof(AiGenerationJobs).GetProperty("ProductName")!.PropertyType, "ProductName is a string");
            Assert.Equal(typeof(string), typeof(AiGenerationJobs).GetProperty("Status")!.PropertyType, "Status is a string");
            Assert.Equal(typeof(string), typeof(AiGenerationJobs).GetProperty("Stage")!.PropertyType, "Stage is a nullable string");
            Assert.Equal(typeof(string), typeof(AiGenerationJobs).GetProperty("ProgressMessage")!.PropertyType, "ProgressMessage is a nullable string");
            Assert.Equal(typeof(int), typeof(AiGenerationJobs).GetProperty("AttemptCount")!.PropertyType, "AttemptCount is an int");
            Assert.Equal(typeof(bool), typeof(AiGenerationJobs).GetProperty("CancelRequested")!.PropertyType, "CancelRequested is a bool");
            Assert.Equal(typeof(DateTime), typeof(AiGenerationJobs).GetProperty("CreatedAt")!.PropertyType, "CreatedAt is a DateTime");
            Assert.Equal(typeof(DateTime?), typeof(AiGenerationJobs).GetProperty("StartedAt")!.PropertyType, "StartedAt is a nullable DateTime");
            Assert.Equal(typeof(DateTime), typeof(AiGenerationJobs).GetProperty("UpdatedAt")!.PropertyType, "UpdatedAt is a DateTime");
            Assert.Equal(typeof(DateTime?), typeof(AiGenerationJobs).GetProperty("CompletedAt")!.PropertyType, "CompletedAt is a nullable DateTime");
            Assert.Equal(typeof(DateTime?), typeof(AiGenerationJobs).GetProperty("NextAttemptAt")!.PropertyType, "NextAttemptAt is a nullable DateTime");
            Assert.Equal(typeof(DateTime?), typeof(AiGenerationJobs).GetProperty("ExpiresAt")!.PropertyType, "ExpiresAt is a nullable DateTime");
            Assert.Equal(typeof(string), typeof(AiGenerationJobs).GetProperty("ErrorCode")!.PropertyType, "ErrorCode is a nullable string");
            Assert.Equal(typeof(string), typeof(AiGenerationJobs).GetProperty("ErrorMessage")!.PropertyType, "ErrorMessage is a nullable string");
            Assert.Equal(typeof(string), typeof(AiGenerationJobs).GetProperty("Result")!.PropertyType, "Result is a nullable string");
            Assert.Equal(typeof(string), typeof(AiGenerationJobs).GetProperty("EditedDraft")!.PropertyType, "EditedDraft is a nullable string");
            Assert.Equal(typeof(Guid?), typeof(AiGenerationJobs).GetProperty("ReplacementJobId")!.PropertyType, "ReplacementJobId is a nullable Guid");
        });

        TestRunner.Test(Suite, "The Users entity carries the job navigation property", () =>
        {
            var property = typeof(Users).GetProperty("AiGenerationJobs");
            Assert.NotNull(property, "Users declares the AiGenerationJobs navigation");
            Assert.True(
                property!.PropertyType.IsGenericType &&
                property.PropertyType.GetGenericTypeDefinition() == typeof(ICollection<>),
                "the navigation is a collection");
        });
    }

    // ---------------------------------------------------------------------
    // The EF configuration
    // ---------------------------------------------------------------------

    private static void RegisterModelConfiguration()
    {
        TestRunner.Test(Suite, "The model builds with the expected table name", () =>
        {
            using var context = CreateContext();
            var entity = context.Model.FindEntityType(typeof(AiGenerationJobs));

            Assert.NotNull(entity, "the entity is part of the model");
            Assert.Equal("AiGenerationJobs", entity!.GetTableName(), "the table name");
        });

        TestRunner.Test(Suite, "The model maps every column to the approved type", () =>
        {
            using var context = CreateContext();
            var entity = context.Model.FindEntityType(typeof(AiGenerationJobs))!;

            var actual = entity.GetProperties()
                .ToDictionary(p => p.Name, p => p.GetColumnType());

            var expected = new Dictionary<string, string>
            {
                ["Id"] = "uuid",
                ["UserId"] = "uuid",
                ["OperationType"] = "character varying(16)",
                ["SteamAppId"] = "integer",
                ["ProductId"] = "uuid",
                ["ProductName"] = "character varying(200)",
                ["Status"] = "character varying(32)",
                ["Stage"] = "character varying(32)",
                ["ProgressMessage"] = "character varying(512)",
                ["AttemptCount"] = "integer",
                ["CancelRequested"] = "boolean",
                ["CreatedAt"] = "timestamp with time zone",
                ["StartedAt"] = "timestamp with time zone",
                ["UpdatedAt"] = "timestamp with time zone",
                ["CompletedAt"] = "timestamp with time zone",
                ["NextAttemptAt"] = "timestamp with time zone",
                ["ExpiresAt"] = "timestamp with time zone",
                ["ErrorCode"] = "character varying(64)",
                ["ErrorMessage"] = "character varying(1024)",
                ["Result"] = "jsonb",
                ["EditedDraft"] = "text",
                ["ReplacementJobId"] = "uuid",
            };

            foreach (var (column, columnType) in expected)
            {
                Assert.True(actual.ContainsKey(column), $"the model maps {column}");
                Assert.Equal(columnType, actual[column], $"the column type of {column}");
            }

            Assert.Equal(expected.Count, actual.Count, "the model maps exactly the approved columns");
        });

        TestRunner.Test(Suite, "The result column is jsonb and the draft column is text", () =>
        {
            using var context = CreateContext();
            var entity = context.Model.FindEntityType(typeof(AiGenerationJobs))!;

            Assert.Equal("jsonb", entity.FindProperty("Result")!.GetColumnType(),
                "the result payload is stored as jsonb, not text");
            Assert.Equal("text", entity.FindProperty("EditedDraft")!.GetColumnType(),
                "the edited draft is stored as text");
        });

        TestRunner.Test(Suite, "The primary key is never generated by the database", () =>
        {
            using var context = CreateContext();
            var entity = context.Model.FindEntityType(typeof(AiGenerationJobs))!;
            var key = entity.FindPrimaryKey()!;

            Assert.Equal("Id", string.Join(", ", key.Properties.Select(p => p.Name)), "the primary key");
            Assert.False(
                key.Properties.Single().ValueGenerated != Microsoft.EntityFrameworkCore.Metadata.ValueGenerated.Never,
                "the application assigns the UUID");
        });

        TestRunner.Test(Suite, "The foreign keys carry the approved delete actions", () =>
        {
            using var context = CreateContext();
            var entity = context.Model.FindEntityType(typeof(AiGenerationJobs))!;

            var userFk = entity.GetForeignKeys().Single(fk => fk.Properties.Single().Name == "UserId");
            var productFk = entity.GetForeignKeys().Single(fk => fk.Properties.Single().Name == "ProductId");
            var replacementFk = entity.GetForeignKeys().Single(fk => fk.Properties.Single().Name == "ReplacementJobId");

            Assert.Equal(DeleteBehavior.Cascade, userFk.DeleteBehavior,
                "deleting an Admin removes their jobs and drafts");
            Assert.Equal(DeleteBehavior.SetNull, productFk.DeleteBehavior,
                "a product deletion preserves the job and its draft");
            Assert.Equal(DeleteBehavior.SetNull, replacementFk.DeleteBehavior,
                "a deleted predecessor does not cascade-delete its successor");
        });

        TestRunner.Test(Suite, "The one-active-job index is unique and filtered on the quoted identifier", () =>
        {
            using var context = CreateContext();
            var entity = context.Model.FindEntityType(typeof(AiGenerationJobs))!;

            var index = entity.GetIndexes().Single(i => i.GetDatabaseName() == "IX_AiGenerationJobs_ActiveUserId");

            Assert.True(index.IsUnique, "the one-active-job index is unique");

            // The filter string is emitted verbatim into
            // "CREATE UNIQUE INDEX ... WHERE ...", and this context's
            // identifiers are quoted PascalCase. The double quotes are
            // therefore part of the filter, not an escape artefact: a
            // lowercase filter would make PostgreSQL raise
            // 'column "status" does not exist' at index-creation time.
            Assert.Equal(
                "\"Status\" IN ('Queued','Processing')",
                index.GetFilter(),
                "the partial-index filter uses the quoted PascalCase identifier");
        });

        TestRunner.Test(Suite, "The supporting indexes are all present", () =>
        {
            using var context = CreateContext();
            var entity = context.Model.FindEntityType(typeof(AiGenerationJobs))!;

            var names = entity.GetIndexes().Select(i => i.GetDatabaseName()).ToHashSet();

            Assert.True(names.Contains("IX_AiGenerationJobs_ActiveUserId"), "the active-job index");
            Assert.True(names.Contains("IX_AiGenerationJobs_Queue"), "the FIFO ordering index");
            Assert.True(names.Contains("IX_AiGenerationJobs_NextAttemptAt"), "the retry-eligibility index");
            Assert.True(names.Contains("IX_AiGenerationJobs_UserId_CreatedAt"), "the owner lookup index");
            Assert.True(names.Contains("IX_AiGenerationJobs_ExpiresAt"), "the retention sweep index");
        });

        TestRunner.Test(Suite, "The owner lookup index is descending on CreatedAt", () =>
        {
            using var context = CreateContext();

            // IsDescending is not carried by the runtime model, so the
            // design-time model is consulted for it.
            var designTimeModel = context.GetService<IDesignTimeModel>().Model;
            var entity = designTimeModel.FindEntityType(typeof(AiGenerationJobs))!;

            var index = entity.GetIndexes()
                .Single(i => i.GetDatabaseName() == "IX_AiGenerationJobs_UserId_CreatedAt");

            Assert.Equal(
                "UserId, CreatedAt",
                string.Join(", ", index.Properties.Select(p => p.Name)),
                "the index columns");
            var descending = index.IsDescending?.ToList() ?? new List<bool>();

            Assert.True(
                descending.Count == 2 &&
                descending[0] == false &&
                descending[1] == true,
                "the index is ascending on UserId and descending on CreatedAt");
        });
    }

    // ---------------------------------------------------------------------
    // The migration DDL
    // ---------------------------------------------------------------------

    private static void RegisterMigrationDdl()
    {
        TestRunner.Test(Suite, "The migration creates the table with the approved column types", () =>
        {
            var ddl = ReadMigrationDdl();

            Assert.Contains(ddl, "\"ProductName\" character varying(200) NOT NULL",
                "ProductName is varchar(200) NOT NULL");
            Assert.Contains(ddl, "\"Result\" jsonb", "Result is jsonb");
            Assert.Contains(ddl, "\"EditedDraft\" text", "EditedDraft is text");
            Assert.Contains(ddl, "\"NextAttemptAt\" timestamp with time zone", "NextAttemptAt is a timestamptz");
            Assert.Contains(ddl, "\"ExpiresAt\" timestamp with time zone", "ExpiresAt is a timestamptz");
            Assert.Contains(ddl, "\"AttemptCount\" integer NOT NULL DEFAULT 0", "AttemptCount defaults to 0");
            Assert.Contains(ddl, "\"CancelRequested\" boolean NOT NULL DEFAULT FALSE", "CancelRequested defaults to false");
            Assert.Contains(ddl, "\"CreatedAt\" timestamp with time zone NOT NULL DEFAULT (NOW())",
                "CreatedAt defaults to NOW()");
        });

        TestRunner.Test(Suite, "The migration declares the three foreign keys with the approved actions", () =>
        {
            var ddl = ReadMigrationDdl();

            Assert.Contains(
                ddl,
                "FOREIGN KEY (\"UserId\") REFERENCES \"Users\" (\"Id\") ON DELETE CASCADE",
                "the owner FK cascades");
            Assert.Contains(
                ddl,
                "FOREIGN KEY (\"ProductId\") REFERENCES \"Products\" (\"Id\") ON DELETE SET NULL",
                "the product FK sets null");
            Assert.Contains(
                ddl,
                "FOREIGN KEY (\"ReplacementJobId\") REFERENCES \"AiGenerationJobs\" (\"Id\") ON DELETE SET NULL",
                "the self FK sets null");
        });

        TestRunner.Test(Suite, "The migration creates the partial unique index with the quoted identifier", () =>
        {
            var ddl = ReadMigrationDdl();

            Assert.Contains(
                ddl,
                "CREATE UNIQUE INDEX \"IX_AiGenerationJobs_ActiveUserId\" ON \"AiGenerationJobs\" (\"UserId\") WHERE \"Status\" IN ('Queued','Processing')",
                "the partial unique index, with the quoted PascalCase identifier");

            Assert.DoesNotContain(ddl, "WHERE \"status\" IN", "the filter is not lowercase");
        });

        TestRunner.Test(Suite, "The migration creates the NextAttemptAt and ExpiresAt indexes", () =>
        {
            var ddl = ReadMigrationDdl();

            Assert.Contains(ddl, "CREATE INDEX \"IX_AiGenerationJobs_NextAttemptAt\" ON \"AiGenerationJobs\" (\"NextAttemptAt\")",
                "the retry-eligibility index");
            Assert.Contains(ddl, "CREATE INDEX \"IX_AiGenerationJobs_ExpiresAt\" ON \"AiGenerationJobs\" (\"ExpiresAt\")",
                "the retention sweep index");
            Assert.Contains(ddl, "CREATE INDEX \"IX_AiGenerationJobs_UserId_CreatedAt\" ON \"AiGenerationJobs\" (\"UserId\", \"CreatedAt\" DESC)",
                "the owner lookup index, descending on CreatedAt");
            Assert.Contains(ddl, "CREATE INDEX \"IX_AiGenerationJobs_Queue\" ON \"AiGenerationJobs\" (\"Status\", \"CreatedAt\", \"Id\")",
                "the FIFO ordering index");
        });

        TestRunner.Test(Suite, "The migration declares every CHECK constraint", () =>
        {
            var ddl = ReadMigrationDdl();

            Assert.Contains(ddl, "\"CHK_AiGenerationJobs_Status_Valid\"", "the status constraint");
            Assert.Contains(ddl, "\"CHK_AiGenerationJobs_Stage_Valid\"", "the stage constraint");
            Assert.Contains(ddl, "\"CHK_AiGenerationJobs_Operation_Valid\"", "the operation constraint");
            Assert.Contains(ddl, "\"CHK_AiGenerationJobs_Active_NoExpiry\"", "the active-job expiry constraint");
            Assert.Contains(ddl, "\"CHK_AiGenerationJobs_Terminal_HasCompletedAt\"", "the terminal CompletedAt constraint");
            Assert.Contains(ddl, "\"CHK_AiGenerationJobs_Operation_Product\"", "the ProductId constraint");
            Assert.Contains(ddl, "\"CHK_AiGenerationJobs_AttemptCount\"", "the attempt-count constraint");
        });

        TestRunner.Test(Suite, "The ProductId CHECK constraint is one-directional", () =>
        {
            var ddl = ReadMigrationDdl();

            Assert.Contains(
                ddl,
                "CHECK (\"OperationType\" = 'Create' AND \"ProductId\" IS NULL OR \"OperationType\" = 'Edit')",
                "the constraint allows an Edit job to lose its ProductId through the FK's SET NULL action");

            Assert.DoesNotContain(
                ddl,
                "\"OperationType\" = 'Edit' AND \"ProductId\" IS NOT NULL",
                "the reverse direction is deliberately absent â€” it would be violated by the FK's own SET NULL action");
        });

        TestRunner.Test(Suite, "The status CHECK constraint uses the approved vocabulary", () =>
        {
            var ddl = ReadMigrationDdl();

            Assert.Contains(
                ddl,
                "CHECK (\"Status\" IN ('Queued','Processing','Completed','Failed','Cancelled'))",
                "the status vocabulary");
        });

        TestRunner.Test(Suite, "The rendered review SQL is present and carries the same DDL", () =>
        {
            var reviewPath = FindRepositoryFile(Path.Combine("Repos", "Migrations", "review_AddAiGenerationJobs.sql"));

            Assert.True(File.Exists(reviewPath), "the review SQL file exists");

            var review = File.ReadAllText(reviewPath);

            Assert.Contains(review, "CREATE TABLE \"AiGenerationJobs\"", "the review SQL creates the table");
            Assert.Contains(review, "\"Result\" jsonb", "the review SQL uses jsonb for the result");
            Assert.Contains(review, "\"CHK_AiGenerationJobs_Operation_Product\"", "the review SQL carries the CHECK constraints");
        });
    }

    // ---------------------------------------------------------------------
    // The service contract
    // ---------------------------------------------------------------------

    private static void RegisterServiceContract()
    {
        TestRunner.Test(Suite, "The service implements every interface member", () =>
        {
            var contract = typeof(IAiGenerationJobService);
            var implementation = typeof(AiGenerationJobService);

            Assert.True(
                contract.IsAssignableFrom(implementation),
                "the implementation satisfies the contract");

            var declared = contract.GetMethods().Select(m => m.Name).OrderBy(n => n, StringComparer.Ordinal).ToList();
            var implemented = implementation.GetMethods()
                .Where(m => !m.IsSpecialName)
                .Select(m => m.Name)
                .Distinct()
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();

            foreach (var member in declared)
            {
                Assert.Contains(implemented, member, $"the implementation provides {member}");
            }
        });

        TestRunner.Test(Suite, "The service declares no HTTP dependency", () =>
        {
            var constructor = typeof(AiGenerationJobService).GetConstructors().Single();

            var parameterTypeNames = constructor.GetParameters()
                .Select(p => p.ParameterType.Name)
                .ToList();

            Assert.False(
                parameterTypeNames.Any(t => t.Contains("HttpClient", StringComparison.OrdinalIgnoreCase)),
                "the job service never reaches the upstream service");
            Assert.False(
                parameterTypeNames.Any(t => t.Contains("ProductAiDescription", StringComparison.Ordinal)),
                "the job service does not depend on the synchronous generation service");
        });

        TestRunner.Test(Suite, "A Create job without a Steam App ID is rejected before any write", async () =>
        {
            using var context = CreateContext();
            var service = new AiGenerationJobService(context);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.CreateJobAsync(Guid.NewGuid(), new AdminAiCreateGenerationJobRequest
                {
                    ProductName = "Aurora's Echo",
                    SteamAppId = null,
                }),
                "a missing Steam App ID is rejected");

            Assert.Equal(400, error.StatusCode, "the rejection is a bad request");
        });

        TestRunner.Test(Suite, "A Steam App ID outside the contract range is rejected", async () =>
        {
            using var context = CreateContext();
            var service = new AiGenerationJobService(context);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.CreateJobAsync(Guid.NewGuid(), new AdminAiCreateGenerationJobRequest
                {
                    ProductName = "Aurora's Echo",
                    SteamAppId = 0,
                }),
                "a zero Steam App ID is rejected");

            Assert.Equal(400, error.StatusCode, "the rejection is a bad request");
        });

        TestRunner.Test(Suite, "An unknown operation type is rejected", async () =>
        {
            using var context = CreateContext();
            var service = new AiGenerationJobService(context);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.CreateJobAsync(Guid.NewGuid(), new AdminAiCreateGenerationJobRequest
                {
                    ProductName = "Aurora's Echo",
                    SteamAppId = 440,
                    OperationType = "Destroy",
                }),
                "an unknown operation type is rejected");

            Assert.Equal(400, error.StatusCode, "the rejection is a bad request");
        });

        TestRunner.Test(Suite, "An Edit job without a product is rejected", async () =>
        {
            using var context = CreateContext();
            var service = new AiGenerationJobService(context);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.CreateJobAsync(Guid.NewGuid(), new AdminAiCreateGenerationJobRequest
                {
                    ProductName = "Aurora's Echo",
                    SteamAppId = 440,
                    OperationType = AiGenerationJobOperationTypes.Edit,
                    ProductId = null,
                }),
                "an Edit job without a product is rejected");

            Assert.Equal(400, error.StatusCode, "the rejection is a bad request");
        });

        TestRunner.Test(Suite, "A Create job carrying a product is rejected", async () =>
        {
            using var context = CreateContext();
            var service = new AiGenerationJobService(context);

            var error = await Assert.ThrowsAsync<ApiException>(
                () => service.CreateJobAsync(Guid.NewGuid(), new AdminAiCreateGenerationJobRequest
                {
                    ProductName = "Aurora's Echo",
                    SteamAppId = 440,
                    OperationType = AiGenerationJobOperationTypes.Create,
                    ProductId = Guid.NewGuid(),
                }),
                "a Create job carrying a product is rejected");

            Assert.Equal(400, error.StatusCode, "the rejection is a bad request");
        });
    }

    // ---------------------------------------------------------------------
    // The DTO contract
    // ---------------------------------------------------------------------

    private static void RegisterDtoContract()
    {
        TestRunner.Test(Suite, "The create request validates the product name length", () =>
        {
            var nameProperty = typeof(AdminAiCreateGenerationJobRequest)
                .GetProperty(nameof(AdminAiCreateGenerationJobRequest.ProductName))!;

            var required = nameProperty.GetCustomAttributes(
                typeof(System.ComponentModel.DataAnnotations.RequiredAttribute), true)
                .Cast<System.ComponentModel.DataAnnotations.RequiredAttribute>()
                .SingleOrDefault();

            Assert.NotNull(required, "the product name is required");
            Assert.False(required!.AllowEmptyStrings, "an empty product name is rejected");

            var length = nameProperty.GetCustomAttributes(
                typeof(System.ComponentModel.DataAnnotations.StringLengthAttribute), true)
                .Cast<System.ComponentModel.DataAnnotations.StringLengthAttribute>()
                .SingleOrDefault();

            Assert.NotNull(length, "the product name length is bounded");
            Assert.Equal(AiLimits.MaxProductNameLength, length!.MaximumLength,
                "the bound matches the upstream contract's limit");
        });

        TestRunner.Test(Suite, "No job DTO exposes a secret", () =>
        {
            var dtoTypes = new[]
            {
                typeof(AdminAiCreateGenerationJobRequest),
                typeof(AdminAiUpdateGenerationJobDraftRequest),
                typeof(AiGenerationJobResponse),
                typeof(AdminAiGenerationJobListResponse),
                typeof(AdminAiCancelGenerationJobResponse),
            };

            foreach (var type in dtoTypes)
            {
                var propertyNames = type.GetProperties().Select(p => p.Name).ToList();

                Assert.False(
                    propertyNames.Any(n => n.Contains("Token", StringComparison.OrdinalIgnoreCase)),
                    $"{type.Name} must not expose a token: {string.Join(", ", propertyNames)}");
                Assert.False(
                    propertyNames.Any(n => n.Contains("BaseUrl", StringComparison.OrdinalIgnoreCase)),
                    $"{type.Name} must not expose a base URL: {string.Join(", ", propertyNames)}");
                Assert.False(
                    propertyNames.Any(n => n.Contains("InternalToken", StringComparison.OrdinalIgnoreCase)),
                    $"{type.Name} must not expose an internal token: {string.Join(", ", propertyNames)}");
            }
        });

        TestRunner.Test(Suite, "The status and stage vocabularies are closed and distinct", () =>
        {
            Assert.Equal(5, AiGenerationJobStatuses.Active.Count + AiGenerationJobStatuses.Terminal.Count,
                "the status vocabulary has exactly five members");

            Assert.True(AiGenerationJobStatuses.IsActive(AiGenerationJobStatuses.Queued), "Queued is active");
            Assert.True(AiGenerationJobStatuses.IsActive(AiGenerationJobStatuses.Processing), "Processing is active");
            Assert.True(AiGenerationJobStatuses.IsTerminal(AiGenerationJobStatuses.Completed), "Completed is terminal");
            Assert.True(AiGenerationJobStatuses.IsTerminal(AiGenerationJobStatuses.Failed), "Failed is terminal");
            Assert.True(AiGenerationJobStatuses.IsTerminal(AiGenerationJobStatuses.Cancelled), "Cancelled is terminal");
            Assert.False(AiGenerationJobStatuses.IsActive(AiGenerationJobStatuses.Completed), "Completed is not active");
            Assert.False(AiGenerationJobStatuses.IsTerminal(AiGenerationJobStatuses.Queued), "Queued is not terminal");
            Assert.False(AiGenerationJobStatuses.IsActive(null), "a null status is not active");
        });
    }

    // ---------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------

    /// <summary>
    /// Builds a context whose model can be inspected without any database
    /// being contacted.
    /// </summary>
    private static HotWaterGasDBContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<HotWaterGasDBContext>()
            .UseNpgsql(UnusedConnectionString)
            .Options;

        return new HotWaterGasDBContext(options);
    }

    /// <summary>
    /// Reads the DDL the migration would emit, from the rendered review SQL.
    /// </summary>
    private static string ReadMigrationDdl()
    {
        var reviewPath = FindRepositoryFile(
            Path.Combine("Repos", "Migrations", "review_AddAiGenerationJobs.sql"));

        if (!File.Exists(reviewPath))
        {
            throw new AssertionException(
                $"The review SQL file was not found at {reviewPath}. " +
                "Run 'dotnet ef migrations script' before the test suite.");
        }

        return File.ReadAllText(reviewPath);
    }

    /// <summary>
    /// Walks up from the test binary to find a file in the backend
    /// repository.
    /// </summary>
    private static string FindRepositoryFile(string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, relativePath);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            var nested = Path.Combine(directory.FullName, "HotWaterGas_BE", relativePath);
            if (File.Exists(nested))
            {
                return nested;
            }

            directory = directory.Parent;
        }

        // Not found: return the most likely path so the caller can report it.
        return Path.Combine(AppContext.BaseDirectory, relativePath);
    }
}
