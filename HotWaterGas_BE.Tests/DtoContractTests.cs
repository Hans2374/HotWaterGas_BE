using System.Text.Json;
using System.Text.Json.Serialization;
using Services.DTOs;

namespace HotWaterGas_BE.Tests;

/// <summary>
/// Tests for the AI DTO contract: how the Python-facing request is
/// serialized, and how the Python response is deserialized.
/// </summary>
/// <remarks>
/// <para>
/// The serialization options used here mirror the ones the production
/// service owns, so the tests assert the real wire format rather than a
/// parallel re-implementation of it.
/// </para>
/// <para>
/// The contract is deliberately minimal on the request side, and richer
/// on the response side: it carries a description-source block and a
/// warning collection, and it drops the conflict and correction-attempt
/// structures the retired draft-shaped contract had. These tests pin
/// that shape down.
/// </para>
/// </remarks>
public static class DtoContractTests
{
    private const string Suite = "DTO contract";

    /// <summary>
    /// The same options the production service uses.
    /// </summary>
    private static readonly JsonSerializerOptions WireOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static void Register()
    {
        RegisterRequestSerialization();
        RegisterResponseDeserialization();
        RegisterPreservation();
    }

    private static void RegisterRequestSerialization()
    {
        TestRunner.Test(Suite, "The request is serialized in snake_case", () =>
        {
            var request = new AdminAiGenerateDescriptionRequest
            {
                ProductName = "Aurora Echo",
                SteamAppId = 440,
            };

            var json = JsonSerializer.Serialize(request, WireOptions);

            Assert.Contains(json, "\"product_name\":\"Aurora Echo\"", "product_name");
            Assert.Contains(json, "\"steam_app_id\":440", "steam_app_id");
            Assert.DoesNotContain(json, "ProductName", "no PascalCase property names leak onto the wire");
        });

        TestRunner.Test(Suite, "Null fields are omitted from the request", () =>
        {
            var request = new AdminAiGenerateDescriptionRequest
            {
                ProductName = "Aurora Echo",
            };

            var json = JsonSerializer.Serialize(request, WireOptions);

            Assert.DoesNotContain(json, "steam_app_id", "an unset Steam App ID is omitted, not sent as null");
            Assert.DoesNotContain(json, "null", "no null values are serialized at all");
        });

        TestRunner.Test(Suite, "The request carries only the name and the App ID", () =>
        {
            var names = typeof(AdminAiGenerateDescriptionRequest)
                .GetProperties()
                .Select(p => p.Name)
                .ToList();

            Assert.Equal(2, names.Count, "the request is deliberately minimal");
            Assert.Contains(names, "ProductName", "the product name");
            Assert.Contains(names, "SteamAppId", "the Steam App ID");
        });

        TestRunner.Test(Suite, "No retired version-specific request type remains", () =>
        {
            // The v1 and v2 request types were retired together with their
            // Python endpoints. Their absence is asserted by the type
            // name itself: if a retired type were reintroduced, this test
            // would fail to compile against the lookup below.
            //
            // The two transitional options holders
            // (ProductAiDescriptionV2Options / ProductAiDescriptionV3Options)
            // are deliberately excluded: they are configuration section
            // names, not wire types, and they are retained on purpose.
            var assembly = typeof(AdminAiGenerateDescriptionRequest).Assembly;

            var retained = new[]
            {
                nameof(ProductAiDescriptionV2Options),
                nameof(ProductAiDescriptionV3Options),
            };

            var retired = assembly
                .GetTypes()
                .Where(t => t.Name.Contains("V1") || t.Name.Contains("V2") || t.Name.Contains("V3"))
                .Where(t => !retained.Contains(t.Name))
                .Select(t => t.FullName)
                .ToList();

            Assert.Equal(0, retired.Count,
                "no version-suffixed AI wire type may remain: " + string.Join(", ", retired));
        });
    }

    private static void RegisterResponseDeserialization()
    {
        TestRunner.Test(Suite, "A nested response is fully deserialized", () =>
        {
            var response = JsonSerializer.Deserialize<AiDescriptionTranslationResponse>(
                FullUpstreamResponse(), WireOptions);

            var translation = Assert.NotNull(response, "the response deserializes");

            Assert.Equal("3", translation.SchemaVersion, "schema version");
            Assert.Equal("vi", translation.Description.Language, "description language");
            Assert.Equal("Aurora's Echo la mot tro choi phiêu lưu.", translation.Description.Text,
                "the translated text");
            Assert.Equal(42, translation.Description.WordCount, "description word count");
            Assert.True(translation.Description.WithinTargetRange, "within target range");
            Assert.Equal("2024-01-15", translation.ReleaseDate.Value, "release date value");
            Assert.Equal(2, translation.Platforms.Values.Count, "the platform count");
            Assert.Equal("Windows", translation.Platforms.Values[0], "the first platform");
            Assert.Equal("Steam Deck", translation.Platforms.Values[1], "the second platform");
            Assert.Equal("Windows 10", translation.SystemRequirements.Minimum.Os.Value, "minimum OS");
            Assert.Equal("Windows 11", translation.SystemRequirements.Recommended.Os.Value, "recommended OS");
            Assert.Equal("i5", translation.SystemRequirements.Minimum.Processor.Value, "minimum processor");
            Assert.Equal("16 GB", translation.SystemRequirements.Recommended.Memory.Value, "recommended memory");
            Assert.Equal("ollama", translation.Model.Provider, "model provider");
            Assert.Equal("qwen3:8b", translation.Model.ModelId, "model id");
            Assert.Equal("v3", translation.Model.PromptVersion, "prompt version");
            Assert.Equal(1234, translation.Model.DurationMs, "model duration");
            Assert.Equal("2024-01-16T10:00:00Z", translation.RetrievedAt, "the retrieval timestamp");
        });

        TestRunner.Test(Suite, "The description-source block is preserved in full", () =>
        {
            var translation = Assert.NotNull(
                JsonSerializer.Deserialize<AiDescriptionTranslationResponse>(
                    FullUpstreamResponse(), WireOptions),
                "the response deserializes");

            var source = translation.DescriptionSource;

            Assert.Equal("detailed_description", source.PrimaryField, "the primary field");
            Assert.Equal(1, source.SupplementaryFields.Count, "the supplementary field count");
            Assert.Equal("about_the_game", source.SupplementaryFields[0], "the supplementary field");
            Assert.Equal(1, source.SkippedFields.Count, "the skipped field count");
            Assert.Equal("short_description", source.SkippedFields[0], "the skipped field");
            Assert.Equal(3, source.BlockCount, "the block count");
            Assert.Equal(1200, source.SourceBytes, "the source bytes");
            Assert.Equal(4000, source.TotalSourceBytes, "the total source bytes");
            Assert.True(source.Truncated, "the truncation flag");
            Assert.Equal(2, source.DroppedBlocks, "the dropped block count");
            Assert.Equal(310, source.SourceTokenCount, "the source token count");
            Assert.False(source.SourceSufficient, "the source sufficiency flag");
            Assert.Equal(350, source.MinSourceTokens, "the source sufficiency threshold");
        });

        TestRunner.Test(Suite, "The warnings are preserved with their code, severity and field path", () =>
        {
            var translation = Assert.NotNull(
                JsonSerializer.Deserialize<AiDescriptionTranslationResponse>(
                    FullUpstreamResponse(), WireOptions),
                "the response deserializes");

            Assert.Equal(3, translation.Warnings.Count, "the warning count");

            var truncated = translation.Warnings[0];
            Assert.Equal(AiWarningCodes.SourceTruncated, truncated.Code, "the first warning code");
            Assert.Equal(AiStatuses.SeverityWarning, truncated.Severity, "the first warning severity");
            Assert.Equal("description_source", truncated.FieldPath, "the first warning field path");
            Assert.NotNullOrWhiteSpace(truncated.Message, "the first warning message");

            var belowTarget = translation.Warnings[1];
            Assert.Equal(AiWarningCodes.TranslationBelowTarget, belowTarget.Code,
                "the below-target warning has its own code");
            Assert.Equal(AiStatuses.SeverityInfo, belowTarget.Severity, "the below-target severity");
            Assert.Equal("description", belowTarget.FieldPath, "the below-target field path");

            var insufficient = translation.Warnings[2];
            Assert.Equal(AiWarningCodes.SourceInsufficient, insufficient.Code,
                "the source-insufficiency warning is distinct from the below-target one");
            Assert.Equal("description_source", insufficient.FieldPath, "the insufficiency field path");
        });

        TestRunner.Test(Suite, "Evidence and its truncation flag are preserved", () =>
        {
            var translation = Assert.NotNull(
                JsonSerializer.Deserialize<AiDescriptionTranslationResponse>(
                    FullUpstreamResponse(), WireOptions),
                "the response deserializes");

            Assert.Equal(2, translation.Evidence.Count, "both evidence entries are present");
            Assert.Equal("e1", translation.Evidence[0].EvidenceId, "the first evidence id");
            Assert.Equal("platforms", translation.Evidence[0].FieldPath, "the first evidence field path");
            Assert.Equal(AiStatuses.SourceSteam, translation.Evidence[0].SourceType,
                "the first evidence source type");
            Assert.True(translation.Evidence[0].Truncated, "the truncated flag survives");
            Assert.False(translation.Evidence[1].Truncated, "an untruncated entry stays untruncated");
            Assert.Contains(translation.Evidence[0].Excerpt ?? "", "Steam Deck",
                "the evidence excerpt is preserved");
        });

        TestRunner.Test(Suite, "The description is never promoted to verified", () =>
        {
            var translation = Assert.NotNull(
                JsonSerializer.Deserialize<AiDescriptionTranslationResponse>(
                    FullUpstreamResponse(), WireOptions),
                "the response deserializes");

            Assert.Equal(AiStatuses.Unverified, translation.Description.Verification.Status,
                "a translated description stays unverified");
            Assert.Equal(AiStatuses.Verified, translation.Platforms.Verification.Status,
                "a verified platform list stays verified");
            Assert.Equal("checked against the store", translation.Platforms.Verification.Note,
                "the verification note is preserved");
            Assert.Equal("2024-01-16T10:00:00Z", translation.Platforms.Verification.CheckedAt,
                "the verification timestamp is preserved");
        });
    }

    private static void RegisterPreservation()
    {
        TestRunner.Test(Suite, "An unknown warning code is kept intact", () =>
        {
            const string json = """
            {
              "schema_version": "3",
              "description": { "text": "Mo ta.", "language": "vi", "word_count": 2 },
              "warnings": [ { "code": "future_code", "severity": "info", "message": "m" } ]
            }
            """;

            var translation = Assert.NotNull(
                JsonSerializer.Deserialize<AiDescriptionTranslationResponse>(json, WireOptions),
                "the response deserializes");

            Assert.Equal("future_code", translation.Warnings[0].Code,
                "an unrecognised upstream code must round-trip, not be coerced");
        });

        TestRunner.Test(Suite, "The response DTO exposes no persistence surface", () =>
        {
            var propertyTypes = typeof(AiDescriptionTranslationResponse)
                .GetProperties()
                .Select(p => p.PropertyType)
                .ToList();

            Assert.True(
                propertyTypes.All(t => t.Namespace?.StartsWith("Services.DTOs") == true
                                       || t.Namespace?.StartsWith("System") == true),
                "the response references only DTO and framework types, never an entity");
        });

        TestRunner.Test(Suite, "The response type is the single translation contract", () =>
        {
            // The response has no conflict collection and no
            // correction-attempt log: those belonged to the retired
            // draft-shaped contract.
            var names = typeof(AiDescriptionTranslationResponse)
                .GetProperties()
                .Select(p => p.Name)
                .ToList();

            Assert.False(names.Contains("Conflicts"), "the response has no conflict collection");
            Assert.False(names.Contains("CorrectionAttempts"), "the response has no correction log");
            Assert.False(names.Contains("Retrieval"), "the retrieval timestamp is a scalar");
        });

        TestRunner.Test(Suite, "The documented limits are stable", () =>
        {
            Assert.Equal(200, AiLimits.MaxProductNameLength, "the product name limit");
            Assert.Equal(8192, AiLimits.MaxRequestBytes, "the aggregate request size limit");
            Assert.Equal(1, AiLimits.MinSteamAppId, "the lowest Steam App ID");
            Assert.Equal(2_147_483_647, AiLimits.MaxSteamAppId, "the highest Steam App ID");
        });

        TestRunner.Test(Suite, "The warning codes are the documented set", () =>
        {
            Assert.Equal("source_truncated", AiWarningCodes.SourceTruncated, "source_truncated");
            Assert.Equal("source_insufficient", AiWarningCodes.SourceInsufficient, "source_insufficient");
            Assert.Equal("translation_below_target", AiWarningCodes.TranslationBelowTarget,
                "translation_below_target");
            Assert.Equal("source_block_dropped", AiWarningCodes.SourceBlockDropped, "source_block_dropped");
            Assert.Equal("description_over_ceiling", AiWarningCodes.DescriptionOverCeiling,
                "description_over_ceiling");
            Assert.Equal("output_language_unverified", AiWarningCodes.OutputLanguageUnverified,
                "output_language_unverified");
            Assert.Equal("output_repetition_detected", AiWarningCodes.OutputRepetitionDetected,
                "output_repetition_detected");
        });

        TestRunner.Test(Suite, "The advisory output-quality warning codes round-trip", () =>
        {
            // The two P2-2 codes are advisory: the .NET layer passes them
            // through verbatim, exactly as it does the source-side codes.
            const string json = """
            {
              "schema_version": "3",
              "description": { "text": "Mo ta.", "language": "vi", "word_count": 2 },
              "warnings": [
                { "code": "output_language_unverified", "severity": "warning", "message": "m", "field_path": "description" },
                { "code": "output_repetition_detected", "severity": "warning", "message": "m", "field_path": "description" }
              ]
            }
            """;

            var translation = Assert.NotNull(
                JsonSerializer.Deserialize<AiDescriptionTranslationResponse>(json, WireOptions),
                "the response deserializes");

            Assert.Equal(2, translation.Warnings.Count, "both advisory warnings survive");
            Assert.Equal(AiWarningCodes.OutputLanguageUnverified, translation.Warnings[0].Code,
                "the language warning keeps its code");
            Assert.Equal(AiWarningCodes.OutputRepetitionDetected, translation.Warnings[1].Code,
                "the repetition warning keeps its code");
            Assert.Equal(AiStatuses.SeverityWarning, translation.Warnings[0].Severity,
                "the language warning carries the warning severity");
            Assert.Equal("description", translation.Warnings[1].FieldPath,
                "the repetition warning names the description field");
        });
    }

    /// <summary>
    /// A representative upstream response, used across the tests.
    /// </summary>
    internal static string FullUpstreamResponse() =>
        """
        {
          "schema_version": "3",
          "description": {
            "text": "Aurora's Echo la mot tro choi phiêu lưu.",
            "language": "vi",
            "word_count": 42,
            "within_target_range": true,
            "verification": { "status": "unverified", "note": null, "checked_at": null },
            "evidence_ids": ["e1"]
          },
          "release_date": {
            "value": "2024-01-15",
            "verification": { "status": "unverified", "note": null, "checked_at": null },
            "evidence_ids": ["e2"]
          },
          "platforms": {
            "values": ["Windows", "Steam Deck"],
            "verification": {
              "status": "verified",
              "note": "checked against the store",
              "checked_at": "2024-01-16T10:00:00Z"
            },
            "evidence_ids": ["e1"]
          },
          "system_requirements": {
            "minimum": {
              "os": { "value": "Windows 10" },
              "processor": { "value": "i5" },
              "memory": { "value": "8 GB" },
              "graphics": { "value": "GTX 1060" },
              "storage": { "value": "20 GB" },
              "notes": { "value": null }
            },
            "recommended": {
              "os": { "value": "Windows 11" },
              "processor": { "value": "i7" },
              "memory": { "value": "16 GB" },
              "graphics": { "value": "RTX 3070" },
              "storage": { "value": "40 GB" },
              "notes": { "value": null }
            }
          },
          "description_source": {
            "primary_field": "detailed_description",
            "supplementary_fields": ["about_the_game"],
            "skipped_fields": ["short_description"],
            "block_count": 3,
            "source_bytes": 1200,
            "total_source_bytes": 4000,
            "truncated": true,
            "dropped_blocks": 2,
            "source_token_count": 310,
            "source_sufficient": false,
            "min_source_tokens": 350
          },
          "warnings": [
            {
              "code": "source_truncated",
              "severity": "warning",
              "message": "The English source was truncated by the source budget.",
              "field_path": "description_source"
            },
            {
              "code": "translation_below_target",
              "severity": "info",
              "message": "The translation is 42 tokens, below the soft target range.",
              "field_path": "description"
            },
            {
              "code": "source_insufficient",
              "severity": "info",
              "message": "The English source carries 310 tokens, below the 350 the target range needs.",
              "field_path": "description_source"
            }
          ],
          "evidence": [
            {
              "evidence_id": "e1",
              "field_path": "platforms",
              "source_type": "steam",
              "source_ref": "store/app/440",
              "retrieved_at": "2024-01-16T10:00:00Z",
              "excerpt": "Supports Windows and Steam Deck",
              "truncated": true
            },
            {
              "evidence_id": "e2",
              "field_path": "release_date",
              "source_type": "steam",
              "source_ref": "store/app/440",
              "retrieved_at": "2024-01-16T10:00:00Z",
              "excerpt": "Release date 2024-01-15",
              "truncated": false
            }
          ],
          "model": {
            "provider": "ollama",
            "model_id": "qwen3:8b",
            "prompt_version": "v3",
            "duration_ms": 1234,
            "finish_reason": "stop",
            "generated_at": "2024-01-16T10:00:00Z"
          },
          "retrieved_at": "2024-01-16T10:00:00Z"
        }
        """;
}
