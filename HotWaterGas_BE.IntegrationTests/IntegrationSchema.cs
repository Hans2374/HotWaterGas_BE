using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using Repos.Models;
using Services.DTOs;
using Services.Implementations;

namespace HotWaterGas_BE.IntegrationTests;

/// <summary>
/// The dedicated schema the suite works in, and the fixture rows it
/// needs.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a schema and not a copy of the application schema.</b> The
/// suite creates its own schema — <c>h_wg_integration</c> — and creates
/// inside it the tables the tests need. The application's <c>public</c>
/// schema is never read, never written, and never migrated. The suite
/// therefore cannot alter the application's data even by accident, and
/// the cleanup is a single, unambiguous <c>DROP SCHEMA ... CASCADE</c>.
/// </para>
/// <para>
/// <b>Why the DDL is a verbatim copy.</b> The <c>AiGenerationJobs</c>
/// table's CHECK constraints and its partial unique index are the
/// subjects of several tests. Those constraints live only in the
/// application's migration, so the suite reproduces that DDL exactly —
/// the same column types, the same CHECK constraint names and bodies, and
/// the same filtered index — rather than approximating them. A test that
/// passed against an approximation would prove nothing.
/// </para>
/// <para>
/// <b>The supporting tables are minimal.</b> <c>Roles</c>,
/// <c>Users</c> and <c>Products</c> exist only so the foreign keys of
/// <c>AiGenerationJobs</c> can be satisfied. They carry the columns the
/// tests use and the NOT NULL constraints the tests depend on.
/// </para>
/// </remarks>
public sealed class IntegrationSchema : IAsyncDisposable
{
    private readonly NpgsqlConnection _connection;
    private readonly string _connectionString;

    private IntegrationSchema(NpgsqlConnection connection, string connectionString)
    {
        _connection = connection;
        _connectionString = connectionString;
    }

    /// <summary>The schema's name.</summary>
    public string SchemaName => IntegrationGate.TestSchema;

    /// <summary>
    /// The validated connection string, with the search path pinned to the
    /// dedicated schema.
    /// </summary>
    /// <remarks>
    /// Every context the suite creates is built from THIS string, not from
    /// the raw environment variable. That is what guarantees the
    /// production service's unqualified table references — and the
    /// application's own raw SQL — resolve inside the dedicated schema and
    /// never inside the application's <c>public</c> schema.
    /// </remarks>
    public string ConnectionString => _connectionString;

    /// <summary>
    /// Creates the dedicated schema, installs the tables inside it, and
    /// returns the harness.
    /// </summary>
    /// <param name="connectionString">The validated connection string.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The harness.</returns>
    public static async Task<IntegrationSchema> CreateAsync(
        string connectionString,
        CancellationToken cancellationToken = default)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);

        var schema = new IntegrationSchema(connection, connectionString);

        try
        {
            await schema.InstallAsync(cancellationToken);
            return schema;
        }
        catch
        {
            await schema.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// A context bound to the dedicated schema.
    /// </summary>
    /// <returns>A context whose search path is the dedicated schema.</returns>
    public HotWaterGasDBContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<HotWaterGasDBContext>()
            .UseNpgsql(_connectionString)
            .Options;

        return new HotWaterGasDBContext(options);
    }

    /// <summary>
    /// Executes a statement against the dedicated schema.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="parameters">The parameters.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of affected rows.</returns>
    public async Task<int> ExecuteAsync(
        string sql,
        object[] parameters,
        CancellationToken cancellationToken = default)
    {
        await using var command = _connection.CreateCommand();
        command.CommandText = sql;

        foreach (var parameter in parameters)
        {
            command.Parameters.Add(parameter);
        }

        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Executes a scalar query against the dedicated schema.
    /// </summary>
    /// <param name="sql">The query.</param>
    /// <param name="parameters">The parameters.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The first column of the first row, or <c>null</c>.</returns>
    public async Task<object?> ScalarAsync(
        string sql,
        object[] parameters,
        CancellationToken cancellationToken = default)
    {
        await using var command = _connection.CreateCommand();
        command.CommandText = sql;

        foreach (var parameter in parameters)
        {
            command.Parameters.Add(parameter);
        }

        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is DBNull ? null : value;
    }

    /// <summary>
    /// Truncates every table in the dedicated schema, so each test starts
    /// from an empty database.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task ResetAsync(CancellationToken cancellationToken = default)
    {
        await ExecuteAsync(
            "TRUNCATE TABLE \"AiGenerationJobs\", \"Products\", \"Users\", \"Roles\" "
            + "RESTART IDENTITY CASCADE;",
            Array.Empty<object>(),
            cancellationToken);
    }

    /// <summary>
    /// Inserts a role.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The role's identifier.</returns>
    public async Task<Guid> SeedRoleAsync(CancellationToken cancellationToken = default)
    {
        var id = Guid.NewGuid();

        await ExecuteAsync(
            "INSERT INTO \"Roles\" (\"Id\", \"Name\") VALUES (@p_id, @p_name);",
            new object[]
            {
                new NpgsqlParameter("p_id", NpgsqlDbType.Uuid) { Value = id },
                new NpgsqlParameter("p_name", NpgsqlDbType.Text) { Value = "Admin" },
            },
            cancellationToken);

        return id;
    }

    /// <summary>
    /// Inserts an Admin.
    /// </summary>
    /// <param name="roleId">The Admin's role.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The Admin's identifier.</returns>
    public async Task<Guid> SeedAdminAsync(Guid roleId, CancellationToken cancellationToken = default)
    {
        var id = Guid.NewGuid();

        await ExecuteAsync(
            "INSERT INTO \"Users\" "
            + "(\"Id\", \"Email\", \"PasswordHash\", \"CreatedAt\", \"RoleId\", \"IsEmailVerified\", "
            + "\"DisplayName\", \"IsSuspended\") "
            + "VALUES (@p_id, @p_email, @p_hash, now(), @p_role_id, true, @p_display_name, false);",
            new object[]
            {
                new NpgsqlParameter("p_id", NpgsqlDbType.Uuid) { Value = id },
                new NpgsqlParameter("p_email", NpgsqlDbType.Text) { Value = $"{id:N}@integration.test" },
                new NpgsqlParameter("p_hash", NpgsqlDbType.Text) { Value = "!integration-hash!" },
                new NpgsqlParameter("p_role_id", NpgsqlDbType.Uuid) { Value = roleId },
                new NpgsqlParameter("p_display_name", NpgsqlDbType.Text) { Value = "Integration Admin" },
            },
            cancellationToken);

        return id;
    }

    /// <summary>
    /// Inserts a product.
    /// </summary>
    /// <param name="name">The product's name.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The product's identifier.</returns>
    public async Task<Guid> SeedProductAsync(
        string name = "Aurora's Echo",
        CancellationToken cancellationToken = default)
    {
        var id = Guid.NewGuid();

        await ExecuteAsync(
            "INSERT INTO \"Products\" "
            + "(\"Id\", \"Name\", \"Description\", \"Price\", \"IsDeleted\", \"IsFeatured\", "
            + "\"Stock\", \"CreatedAt\", \"Slug\", \"UpdatedAt\") "
            + "VALUES (@p_id, @p_name, @p_description, 0, false, false, 0, now(), @p_slug, now());",
            new object[]
            {
                new NpgsqlParameter("p_id", NpgsqlDbType.Uuid) { Value = id },
                new NpgsqlParameter("p_name", NpgsqlDbType.Text) { Value = name },
                new NpgsqlParameter("p_description", NpgsqlDbType.Text) { Value = "An integration fixture." },
                new NpgsqlParameter("p_slug", NpgsqlDbType.Text) { Value = $"fixture-{id:N}" },
            },
            cancellationToken);

        return id;
    }

    /// <summary>
    /// Inserts a job row directly, bypassing the service.
    /// </summary>
    /// <param name="ownerId">The owning Admin.</param>
    /// <param name="status">The job's status.</param>
    /// <param name="createdAt">The job's creation time.</param>
    /// <param name="nextAttemptAt">The job's retry schedule.</param>
    /// <param name="expiresAt">The job's retention deadline.</param>
    /// <param name="operationType">The job's operation type.</param>
    /// <param name="productId">The job's target product.</param>
    /// <param name="productName">The job's product name of record.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The job's identifier.</returns>
    public async Task<Guid> SeedJobAsync(
        Guid ownerId,
        string status = AiGenerationJobStatuses.Queued,
        DateTime? createdAt = null,
        DateTime? nextAttemptAt = null,
        DateTime? expiresAt = null,
        string operationType = AiGenerationJobOperationTypes.Create,
        Guid? productId = null,
        string productName = "Aurora's Echo",
        CancellationToken cancellationToken = default)
    {
        var id = Guid.NewGuid();
        var created = createdAt ?? DateTime.UtcNow;

        await ExecuteAsync(
            """
            INSERT INTO "AiGenerationJobs"
            ("Id", "UserId", "OperationType", "SteamAppId", "ProductId", "ProductName",
             "Status", "Stage", "ProgressMessage", "AttemptCount", "CancelRequested",
             "CreatedAt", "StartedAt", "UpdatedAt", "CompletedAt", "NextAttemptAt",
             "ExpiresAt", "ErrorCode", "ErrorMessage", "Result", "EditedDraft",
             "ReplacementJobId")
            VALUES
            (@p_id, @p_user_id, @p_operation, 440, @p_product_id, @p_product_name,
             @p_status, NULL, NULL, 0, false,
             @p_created_at, NULL, @p_created_at, @p_completed_at, @p_next_attempt_at,
             @p_expires_at, NULL, NULL, NULL, NULL,
             NULL);
            """,
            new object[]
            {
                new NpgsqlParameter("p_id", NpgsqlDbType.Uuid) { Value = id },
                new NpgsqlParameter("p_user_id", NpgsqlDbType.Uuid) { Value = ownerId },
                new NpgsqlParameter("p_operation", NpgsqlDbType.Varchar) { Value = operationType },
                new NpgsqlParameter("p_product_id", NpgsqlDbType.Uuid)
                {
                    Value = productId is null ? DBNull.Value : productId.Value,
                },
                new NpgsqlParameter("p_product_name", NpgsqlDbType.Varchar) { Value = productName },
                new NpgsqlParameter("p_status", NpgsqlDbType.Varchar) { Value = status },
                new NpgsqlParameter("p_created_at", NpgsqlDbType.TimestampTz) { Value = created },
                new NpgsqlParameter("p_completed_at", NpgsqlDbType.TimestampTz)
                {
                    // A terminal row must carry a completion time — the
                    // database enforces it. An active row has none.
                    Value = AiGenerationJobStatuses.IsTerminal(status)
                        ? created
                        : DBNull.Value,
                },
                new NpgsqlParameter("p_next_attempt_at", NpgsqlDbType.TimestampTz)
                {
                    Value = nextAttemptAt is null ? DBNull.Value : nextAttemptAt.Value,
                },
                new NpgsqlParameter("p_expires_at", NpgsqlDbType.TimestampTz)
                {
                    Value = expiresAt is null ? DBNull.Value : expiresAt.Value,
                },
            },
            cancellationToken);

        return id;
    }

    /// <summary>
    /// Reads a job row's status.
    /// </summary>
    /// <param name="jobId">The job's identifier.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The status, or <c>null</c> when the row does not exist.</returns>
    public async Task<string?> StatusOfAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        var value = await ScalarAsync(
            "SELECT \"Status\" FROM \"AiGenerationJobs\" WHERE \"Id\" = @p_id;",
            new object[] { new NpgsqlParameter("p_id", NpgsqlDbType.Uuid) { Value = jobId } },
            cancellationToken);

        return value as string;
    }

    /// <summary>
    /// Counts the rows in the job table.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The row count.</returns>
    public async Task<long> CountJobsAsync(CancellationToken cancellationToken = default)
    {
        var value = await ScalarAsync(
            "SELECT COUNT(*) FROM \"AiGenerationJobs\";",
            Array.Empty<object>(),
            cancellationToken);

        return value is null ? 0 : Convert.ToInt64(value);
    }

    /// <summary>
    /// Creates the schema and installs the tables inside it.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    private async Task InstallAsync(CancellationToken cancellationToken)
    {
        // The schema is created only inside the dedicated namespace. The
        // application's `public` schema is never referenced.
        await ExecuteAsync(
            $"CREATE SCHEMA IF NOT EXISTS \"{SchemaName}\";",
            Array.Empty<object>(),
            cancellationToken);

        await ExecuteAsync(
            $"SET search_path TO \"{SchemaName}\";",
            Array.Empty<object>(),
            cancellationToken);

        // The supporting tables. They exist only to satisfy the foreign
        // keys of the job table.
        await ExecuteAsync(
            """
            CREATE TABLE IF NOT EXISTS "Roles" (
                "Id" uuid NOT NULL,
                "Name" text NOT NULL,
                CONSTRAINT "PK_Roles" PRIMARY KEY ("Id")
            );
            """,
            Array.Empty<object>(),
            cancellationToken);

        await ExecuteAsync(
            """
            CREATE TABLE IF NOT EXISTS "Users" (
                "Id" uuid NOT NULL,
                "Email" text NOT NULL,
                "PasswordHash" text NULL,
                "CreatedAt" timestamp with time zone NOT NULL,
                "RoleId" uuid NOT NULL,
                "IsEmailVerified" boolean NOT NULL,
                "DisplayName" character varying(100) NOT NULL DEFAULT '',
                "GoogleId" text NULL,
                "IsSuspended" boolean NOT NULL DEFAULT false,
                "RefreshToken" character varying(512) NULL,
                "RefreshTokenExpiresAt" timestamp with time zone NULL,
                CONSTRAINT "PK_Users" PRIMARY KEY ("Id"),
                CONSTRAINT "FK_Users_Roles_RoleId" FOREIGN KEY ("RoleId") REFERENCES "Roles" ("Id")
            );
            """,
            Array.Empty<object>(),
            cancellationToken);

        await ExecuteAsync(
            """
            CREATE TABLE IF NOT EXISTS "Products" (
                "Id" uuid NOT NULL,
                "Name" text NOT NULL,
                "Description" text NOT NULL,
                "Price" decimal(18,2) NOT NULL,
                "DiscountId" uuid NULL,
                "IsDeleted" boolean NOT NULL,
                "IsFeatured" boolean NOT NULL DEFAULT false,
                "Stock" integer NOT NULL,
                "CreatedAt" timestamp with time zone NOT NULL,
                "Slug" text NOT NULL DEFAULT '',
                "UpdatedAt" timestamp with time zone NOT NULL,
                "PublisherId" uuid NULL,
                "DeveloperId" uuid NULL,
                CONSTRAINT "PK_Products" PRIMARY KEY ("Id")
            );
            """,
            Array.Empty<object>(),
            cancellationToken);

        // ── The job table — a verbatim copy of the application's DDL ──
        //
        // The CHECK constraints and the filtered unique index are the
        // subjects of several tests, so they are reproduced exactly as
        // the application's migration states them.
        await ExecuteAsync(
            """
            CREATE TABLE IF NOT EXISTS "AiGenerationJobs" (
                "Id" uuid NOT NULL,
                "UserId" uuid NOT NULL,
                "OperationType" character varying(16) NOT NULL,
                "SteamAppId" integer NOT NULL,
                "ProductId" uuid NULL,
                "ProductName" character varying(200) NOT NULL,
                "Status" character varying(32) NOT NULL,
                "Stage" character varying(32) NULL,
                "ProgressMessage" character varying(512) NULL,
                "AttemptCount" integer NOT NULL DEFAULT 0,
                "CancelRequested" boolean NOT NULL DEFAULT false,
                "CreatedAt" timestamp with time zone NOT NULL DEFAULT (NOW()),
                "StartedAt" timestamp with time zone NULL,
                "UpdatedAt" timestamp with time zone NOT NULL DEFAULT (NOW()),
                "CompletedAt" timestamp with time zone NULL,
                "NextAttemptAt" timestamp with time zone NULL,
                "ExpiresAt" timestamp with time zone NULL,
                "ErrorCode" character varying(64) NULL,
                "ErrorMessage" character varying(1024) NULL,
                "Result" jsonb NULL,
                "EditedDraft" text NULL,
                "ReplacementJobId" uuid NULL,
                CONSTRAINT "PK_AiGenerationJobs" PRIMARY KEY ("Id"),
                CONSTRAINT "FK_AiGenerationJobs_AiGenerationJobs_ReplacementJobId"
                    FOREIGN KEY ("ReplacementJobId") REFERENCES "AiGenerationJobs" ("Id") ON DELETE SET NULL,
                CONSTRAINT "FK_AiGenerationJobs_Products_ProductId"
                    FOREIGN KEY ("ProductId") REFERENCES "Products" ("Id") ON DELETE SET NULL,
                CONSTRAINT "FK_AiGenerationJobs_Users_UserId"
                    FOREIGN KEY ("UserId") REFERENCES "Users" ("Id") ON DELETE CASCADE
            );
            """,
            Array.Empty<object>(),
            cancellationToken);

        await ExecuteAsync(
            """
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_AiGenerationJobs_ActiveUserId"
                ON "AiGenerationJobs" ("UserId") WHERE "Status" IN ('Queued','Processing');
            """,
            Array.Empty<object>(),
            cancellationToken);

        await ExecuteAsync(
            """
            CREATE INDEX IF NOT EXISTS "IX_AiGenerationJobs_ExpiresAt"
                ON "AiGenerationJobs" ("ExpiresAt");
            """,
            Array.Empty<object>(),
            cancellationToken);

        await ExecuteAsync(
            """
            CREATE INDEX IF NOT EXISTS "IX_AiGenerationJobs_NextAttemptAt"
                ON "AiGenerationJobs" ("NextAttemptAt");
            """,
            Array.Empty<object>(),
            cancellationToken);

        await ExecuteAsync(
            """
            CREATE INDEX IF NOT EXISTS "IX_AiGenerationJobs_ProductId"
                ON "AiGenerationJobs" ("ProductId");
            """,
            Array.Empty<object>(),
            cancellationToken);

        await ExecuteAsync(
            """
            CREATE INDEX IF NOT EXISTS "IX_AiGenerationJobs_Queue"
                ON "AiGenerationJobs" ("Status", "CreatedAt", "Id");
            """,
            Array.Empty<object>(),
            cancellationToken);

        await ExecuteAsync(
            """
            CREATE INDEX IF NOT EXISTS "IX_AiGenerationJobs_ReplacementJobId"
                ON "AiGenerationJobs" ("ReplacementJobId");
            """,
            Array.Empty<object>(),
            cancellationToken);

        await ExecuteAsync(
            """
            CREATE INDEX IF NOT EXISTS "IX_AiGenerationJobs_UserId_CreatedAt"
                ON "AiGenerationJobs" ("UserId", "CreatedAt" DESC);
            """,
            Array.Empty<object>(),
            cancellationToken);

        // The CHECK constraints — the same bodies, under the same names,
        // as the application's migration states them.
        await ExecuteAsync(
            """
            ALTER TABLE "AiGenerationJobs"
                DROP CONSTRAINT IF EXISTS "CHK_AiGenerationJobs_Status_Valid";
            ALTER TABLE "AiGenerationJobs"
                ADD CONSTRAINT "CHK_AiGenerationJobs_Status_Valid"
                CHECK ("Status" IN ('Queued','Processing','Completed','Failed','Cancelled'));
            """,
            Array.Empty<object>(),
            cancellationToken);

        await ExecuteAsync(
            """
            ALTER TABLE "AiGenerationJobs"
                DROP CONSTRAINT IF EXISTS "CHK_AiGenerationJobs_Stage_Valid";
            ALTER TABLE "AiGenerationJobs"
                ADD CONSTRAINT "CHK_AiGenerationJobs_Stage_Valid"
                CHECK ("Stage" IS NULL OR "Stage" IN ('FetchingData','Generating','Regenerating'));
            """,
            Array.Empty<object>(),
            cancellationToken);

        await ExecuteAsync(
            """
            ALTER TABLE "AiGenerationJobs"
                DROP CONSTRAINT IF EXISTS "CHK_AiGenerationJobs_Operation_Valid";
            ALTER TABLE "AiGenerationJobs"
                ADD CONSTRAINT "CHK_AiGenerationJobs_Operation_Valid"
                CHECK ("OperationType" IN ('Create','Edit'));
            """,
            Array.Empty<object>(),
            cancellationToken);

        await ExecuteAsync(
            """
            ALTER TABLE "AiGenerationJobs"
                DROP CONSTRAINT IF EXISTS "CHK_AiGenerationJobs_Active_NoExpiry";
            ALTER TABLE "AiGenerationJobs"
                ADD CONSTRAINT "CHK_AiGenerationJobs_Active_NoExpiry"
                CHECK ("Status" NOT IN ('Queued','Processing') OR "ExpiresAt" IS NULL);
            """,
            Array.Empty<object>(),
            cancellationToken);

        await ExecuteAsync(
            """
            ALTER TABLE "AiGenerationJobs"
                DROP CONSTRAINT IF EXISTS "CHK_AiGenerationJobs_Terminal_HasCompletedAt";
            ALTER TABLE "AiGenerationJobs"
                ADD CONSTRAINT "CHK_AiGenerationJobs_Terminal_HasCompletedAt"
                CHECK ("Status" IN ('Queued','Processing') OR "CompletedAt" IS NOT NULL);
            """,
            Array.Empty<object>(),
            cancellationToken);

        await ExecuteAsync(
            """
            ALTER TABLE "AiGenerationJobs"
                DROP CONSTRAINT IF EXISTS "CHK_AiGenerationJobs_Operation_Product";
            ALTER TABLE "AiGenerationJobs"
                ADD CONSTRAINT "CHK_AiGenerationJobs_Operation_Product"
                CHECK ("OperationType" = 'Create' AND "ProductId" IS NULL OR "OperationType" = 'Edit');
            """,
            Array.Empty<object>(),
            cancellationToken);

        await ExecuteAsync(
            """
            ALTER TABLE "AiGenerationJobs"
                DROP CONSTRAINT IF EXISTS "CHK_AiGenerationJobs_AttemptCount";
            ALTER TABLE "AiGenerationJobs"
                ADD CONSTRAINT "CHK_AiGenerationJobs_AttemptCount"
                CHECK ("AttemptCount" >= 0);
            """,
            Array.Empty<object>(),
            cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        try
        {
            // The cleanup removes ONLY the schema the suite created. The
            // application's `public` schema is never referenced, so it
            // cannot be affected.
            await ExecuteAsync(
                $"DROP SCHEMA IF EXISTS \"{SchemaName}\" CASCADE;",
                Array.Empty<object>(),
                CancellationToken.None);
        }
        catch
        {
            // A cleanup failure must never mask the test outcome. The
            // schema is disposable; the next run recreates it.
        }
        finally
        {
            await _connection.DisposeAsync();
        }
    }
}
