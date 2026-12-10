using System.Text.Json;
using Services.DTOs;

namespace HotWaterGas_BE.Tests;

/// <summary>
/// Offline tests for the product name that belongs to a persisted AI
/// draft.
/// </summary>
/// <remarks>
/// <para>
/// <b>The root cause this fixes.</b> The persisted draft — the job row's
/// <c>Result</c> column — carried the translated description and the
/// deterministic Steam facts, but <b>no product name</b>. The name lived
/// only in the browser's transient Steam selection, so it was gone after a
/// refresh, a navigation, or a logout and a later login, and "Apply to
/// Form" had nothing to fill the product's name field with.
/// </para>
/// <para>
/// <b>Where the name comes from.</b> The upstream's retrieval records the
/// title Steam reported for the asserted App ID as an evidence entry
/// under the field path <c>name</c>, and the upstream's identity check
/// has already proved that this title is the game the generation was
/// requested for. It is therefore the exact title the administrator
/// selected, and it is the authoritative answer for both a <c>Create</c>
/// and an <c>Edit</c> job.
/// </para>
/// <para>
/// <b>No schema change.</b> The name travels inside the draft's own
/// <c>jsonb</c> payload, which is schemaless. A draft persisted before
/// this field existed carries no name and still restores — no name is
/// invented for it.
/// </para>
/// </remarks>
public static class AiDraftProductNameTests
{
    private const string Suite = "AI draft product name";

    /// <summary>The Steam title the administrator explicitly selected.</summary>
    private const string SteamTitle = "Aurora's Echo";

    /// <summary>
    /// The options the persisted payload is read back with.
    /// </summary>
    /// <remarks>
    /// The same snake_case policy the worker and the controller use, so
    /// the test reads exactly what a real restoration reads.
    /// </remarks>
    private static readonly JsonSerializerOptions ResultJsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    public static void Register()
    {
        RegisterDraftCreation();
        RegisterLegacyDrafts();
        RegisterPersistenceContract();
    }

    // ---------------------------------------------------------------------
    // The draft's creation
    // ---------------------------------------------------------------------

    private static void RegisterDraftCreation()
    {
        TestRunner.Test(Suite, "The name is read from the Steam title evidence", () =>
        {
            var response = ResponseWithTitle(SteamTitle);

            var resolved = Resolve(response, AiGenerationJobOperationTypes.Create, SteamTitle);

            Assert.Equal(SteamTitle, resolved, "the Steam title is the draft's name");
        });

        TestRunner.Test(Suite, "The Steam App ID is not part of the name", () =>
        {
            var response = ResponseWithTitle(SteamTitle);

            var resolved = Resolve(response, AiGenerationJobOperationTypes.Create, SteamTitle);

            Assert.Equal(SteamTitle, resolved, "the name is the title alone");
            Assert.False(
                resolved!.Contains("440", StringComparison.Ordinal),
                "the App ID never leaks into the name");
        });

        TestRunner.Test(Suite, "The title is taken from the Steam evidence, not the job's name", () =>
        {
            // An `Edit` job's persisted name is the **product row's** name,
            // which is the shop's own name and not a Steam title. The Steam
            // title must still win.
            var response = ResponseWithTitle(SteamTitle);

            var resolved = Resolve(response, AiGenerationJobOperationTypes.Edit, "My Shop Product");

            Assert.Equal(SteamTitle, resolved,
                "the Steam title wins over the product row's name");
        });

        TestRunner.Test(Suite, "A Create job falls back to its own name when there is no title evidence", () =>
        {
            // A `Create` job's persisted name IS the selected title — the
            // client sent it — so it is a correct fallback.
            var response = new AiDescriptionTranslationResponse
            {
                SchemaVersion = "3",
                Description = new AiTranslatedDescriptionDto { Text = "Mô tả." },
            };

            var resolved = Resolve(response, AiGenerationJobOperationTypes.Create, SteamTitle);

            Assert.Equal(SteamTitle, resolved, "the job's own name is used");
        });

        TestRunner.Test(Suite, "An Edit job never falls back to the product row's name", () =>
        {
            // The product row's name is not a Steam title. Writing it into
            // a Steam draft would rename the product to the shop's own name
            // when the draft is applied.
            var response = new AiDescriptionTranslationResponse
            {
                SchemaVersion = "3",
                Description = new AiTranslatedDescriptionDto { Text = "Mô tả." },
            };

            var resolved = Resolve(response, AiGenerationJobOperationTypes.Edit, "My Shop Product");

            Assert.Null(resolved, "no name is established");
        });

        TestRunner.Test(Suite, "A truncated title evidence yields no name", () =>
        {
            // A cut-off title would be a different string from the title
            // the administrator selected, so it must never be applied.
            var response = new AiDescriptionTranslationResponse
            {
                SchemaVersion = "3",
                Description = new AiTranslatedDescriptionDto { Text = "Mô tả." },
                Evidence = new List<AiEvidenceDto>
                {
                    new()
                    {
                        EvidenceId = "steam:440:name",
                        FieldPath = "name",
                        SourceType = "steam",
                        Excerpt = SteamTitle[..4],
                        Truncated = true,
                    },
                },
            };

            var resolved = Resolve(response, AiGenerationJobOperationTypes.Create, SteamTitle);

            Assert.Equal(SteamTitle, resolved,
                "a truncated title is not used, so the Create fallback applies");
        });

        TestRunner.Test(Suite, "A blank title evidence yields no name", () =>
        {
            var response = new AiDescriptionTranslationResponse
            {
                SchemaVersion = "3",
                Description = new AiTranslatedDescriptionDto { Text = "Mô tả." },
                Evidence = new List<AiEvidenceDto>
                {
                    new()
                    {
                        EvidenceId = "steam:440:name",
                        FieldPath = "name",
                        SourceType = "steam",
                        Excerpt = "   ",
                    },
                },
            };

            var resolved = Resolve(response, AiGenerationJobOperationTypes.Edit, "My Shop Product");

            Assert.Null(resolved, "a blank title is not a title");
        });

        TestRunner.Test(Suite, "Evidence for another field is not mistaken for the title", () =>
        {
            var response = new AiDescriptionTranslationResponse
            {
                SchemaVersion = "3",
                Description = new AiTranslatedDescriptionDto { Text = "Mô tả." },
                Evidence = new List<AiEvidenceDto>
                {
                    new()
                    {
                        EvidenceId = "steam:440:platforms",
                        FieldPath = "platforms",
                        SourceType = "steam",
                        Excerpt = "Windows, macOS",
                    },
                },
            };

            var resolved = Resolve(response, AiGenerationJobOperationTypes.Edit, "My Shop Product");

            Assert.Null(resolved, "only the name evidence names the game");
        });
    }

    // ---------------------------------------------------------------------
    // The legacy drafts
    // ---------------------------------------------------------------------

    private static void RegisterLegacyDrafts()
    {
        TestRunner.Test(Suite, "A legacy draft with no name still deserialises", () =>
        {
            // A draft persisted before the name was stored.
            const string legacy = """
                {"schema_version":"3","description":{"text":"Mô tả tiếng Việt.","language":"vi","word_count":3}}
                """;

            var translation = JsonSerializer.Deserialize<AiDescriptionTranslationResponse>(
                legacy, ResultJsonOptions);

            Assert.NotNull(translation, "the legacy draft deserialises");
            Assert.Null(translation!.ProductName, "the legacy draft carries no name");
            Assert.Equal("Mô tả tiếng Việt.", translation.Description.Text,
                "the legacy draft still carries its description");
        });

        TestRunner.Test(Suite, "A legacy draft round trips without a name", () =>
        {
            var legacy = new AiDescriptionTranslationResponse
            {
                SchemaVersion = "3",
                Description = new AiTranslatedDescriptionDto { Text = "Mô tả." },
            };

            var json = JsonSerializer.Serialize(legacy, ResultJsonOptions);
            var readBack = JsonSerializer.Deserialize<AiDescriptionTranslationResponse>(
                json, ResultJsonOptions);

            Assert.NotNull(readBack, "the draft round trips");
            Assert.Null(readBack!.ProductName, "no name is invented");
        });

        TestRunner.Test(Suite, "A draft with a name round trips with its name", () =>
        {
            var draft = new AiDescriptionTranslationResponse
            {
                SchemaVersion = "3",
                ProductName = SteamTitle,
                Description = new AiTranslatedDescriptionDto { Text = "Mô tả." },
            };

            var json = JsonSerializer.Serialize(draft, ResultJsonOptions);
            var readBack = JsonSerializer.Deserialize<AiDescriptionTranslationResponse>(
                json, ResultJsonOptions);

            Assert.NotNull(readBack, "the draft round trips");
            Assert.Equal(SteamTitle, readBack!.ProductName, "the name survives the round trip");
        });
    }

    // ---------------------------------------------------------------------
    // The persistence contract
    // ---------------------------------------------------------------------

    private static void RegisterPersistenceContract()
    {
        TestRunner.Test(Suite, "The name needs no database column", () =>
        {
            // The name lives inside the draft's `jsonb` payload, so the
            // table's approved column list is unchanged and no migration
            // is required.
            var nameProperty = typeof(AiDescriptionTranslationResponse)
                .GetProperty(nameof(AiDescriptionTranslationResponse.ProductName));

            Assert.NotNull(nameProperty, "the response carries the name");
            Assert.Equal(typeof(string), nameProperty!.PropertyType, "the name is a string");
        });

        TestRunner.Test(Suite, "The name is optional on the wire", () =>
        {
            // It must not be required: a legacy payload has no name, and
            // deserialising one must not fail.
            var required = typeof(AiDescriptionTranslationResponse)
                .GetProperty(nameof(AiDescriptionTranslationResponse.ProductName))!
                .GetCustomAttributes(
                    typeof(System.ComponentModel.DataAnnotations.RequiredAttribute), true)
                .Length;

            Assert.Equal(0, required, "the name is not required");
        });
    }

    // ---------------------------------------------------------------------
    // The helpers
    // ---------------------------------------------------------------------

    /// <summary>
    /// Build an upstream response that carries the Steam title as its
    /// name evidence.
    /// </summary>
    private static AiDescriptionTranslationResponse ResponseWithTitle(string title)
    {
        return new AiDescriptionTranslationResponse
        {
            SchemaVersion = "3",
            Description = new AiTranslatedDescriptionDto { Text = "Mô tả." },
            Evidence = new List<AiEvidenceDto>
            {
                new()
                {
                    EvidenceId = "steam:440:name",
                    FieldPath = "name",
                    SourceType = "steam",
                    SourceRef = "https://store.steampowered.com/api/appdetails?appids=440",
                    SourceField = "name",
                    Excerpt = title,
                    Truncated = false,
                },
            },
        };
    }

    /// <summary>
    /// Invoke the worker's name resolution.
    /// </summary>
    /// <remarks>
    /// The resolver is a private static method on the worker, so it is
    /// invoked the way the worker invokes it — through reflection. The
    /// test asserts the worker's own behaviour, not a copy of it.
    /// </remarks>
    private static string? Resolve(
        AiDescriptionTranslationResponse response,
        string operationType,
        string jobProductName)
    {
        var method = typeof(HotWaterGas_BE.Background.AiGenerationWorker).GetMethod(
            "ResolveDraftProductName",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);

        Assert.NotNull(method, "the resolver exists");

        var claim = new AiGenerationJobWorkItem
        {
            JobId = Guid.NewGuid(),
            OwnerId = Guid.NewGuid(),
            OperationType = operationType,
            SteamAppId = 440,
            ProductName = jobProductName,
            Status = AiGenerationJobStatuses.Processing,
        };

        return (string?)method!.Invoke(null, new object[] { claim, response });
    }
}
