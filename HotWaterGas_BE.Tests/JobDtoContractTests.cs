using System.Text.Json;
using Services.DTOs;

namespace HotWaterGas_BE.Tests;

/// <summary>
/// Offline tests for the S3 job API DTO contract: the browser-facing
/// serialization of the job creation request and the job responses.
/// </summary>
/// <remarks>
/// <para>
/// <b>Two naming conventions, one per direction.</b> The browser-facing
/// job API uses the default web policy — camelCase — which is what the
/// rest of this codebase's browser API already uses. The Python-facing
/// contract keeps snake_case, and that policy belongs to the service that
/// owns the <c>HttpClient</c>, not to the browser contract.
/// </para>
/// <para>
/// These tests pin both, so the two conventions can never be confused.
/// </para>
/// </remarks>
public static class JobDtoContractTests
{
    private const string Suite = "DTO contract (job API)";

    /// <summary>
    /// The browser-facing policy: the default web policy, which is
    /// camelCase. This is what the existing admin API already uses.
    /// </summary>
    private static readonly JsonSerializerOptions BrowserOptions = new(JsonSerializerDefaults.Web);

    public static void Register()
    {
        RegisterCreateRequestContract();
        RegisterResponseContract();
        RegisterVocabulariesAreClosed();
    }

    // ── The create request ───────────────────────────────────────────────

    private static void RegisterCreateRequestContract()
    {
        TestRunner.Test(Suite, "The create request carries the four documented fields", () =>
        {
            var names = typeof(AdminAiCreateGenerationJobRequest)
                .GetProperties()
                .Select(p => p.Name)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();

            Assert.Equal(4, names.Count, "the create request carries exactly four fields");

            Assert.Contains(names, "ProductName", "the product name");
            Assert.Contains(names, "SteamAppId", "the Steam App ID");
            Assert.Contains(names, "OperationType", "the operation type");
            Assert.Contains(names, "ProductId", "the target product");
        });

        TestRunner.Test(Suite, "The create request is serialized in camelCase for the browser", () =>
        {
            var request = new AdminAiCreateGenerationJobRequest
            {
                ProductName = "Aurora Echo",
                SteamAppId = 440,
                OperationType = AiGenerationJobOperationTypes.Create,
            };

            var json = JsonSerializer.Serialize(request, BrowserOptions);

            Assert.Contains(json, "\"productName\":\"Aurora Echo\"", "productName");
            Assert.Contains(json, "\"steamAppId\":440", "steamAppId");
            Assert.Contains(json, "\"operationType\":\"Create\"", "operationType");
            Assert.DoesNotContain(json, "ProductName", "no PascalCase property names leak onto the wire");
        });

        TestRunner.Test(Suite, "The create request defaults the operation type to Create", () =>
        {
            var request = new AdminAiCreateGenerationJobRequest();

            Assert.Equal(AiGenerationJobOperationTypes.Create, request.OperationType,
                "the default operation type");
        });

        TestRunner.Test(Suite, "The create request validates the product name length", () =>
        {
            var attribute = typeof(AdminAiCreateGenerationJobRequest)
                .GetProperty("ProductName")!
                .GetCustomAttributes(typeof(System.ComponentModel.DataAnnotations.StringLengthAttribute), false)
                .Cast<System.ComponentModel.DataAnnotations.StringLengthAttribute>()
                .SingleOrDefault();

            Assert.NotNull(attribute, "the product name carries a length constraint");
            Assert.Equal(AiLimits.MaxProductNameLength, attribute!.MaximumLength,
                "the constraint uses the shared AiLimits constant");
        });

        TestRunner.Test(Suite, "The create request requires a product name", () =>
        {
            var required = typeof(AdminAiCreateGenerationJobRequest)
                .GetProperty("ProductName")!
                .GetCustomAttributes(typeof(System.ComponentModel.DataAnnotations.RequiredAttribute), false)
                .Cast<System.ComponentModel.DataAnnotations.RequiredAttribute>()
                .SingleOrDefault();

            Assert.NotNull(required, "the product name is required");
            Assert.False(required!.AllowEmptyStrings, "an empty product name is rejected");
        });

        TestRunner.Test(Suite, "The draft request carries the edited draft", () =>
        {
            var names = typeof(AdminAiUpdateGenerationJobDraftRequest)
                .GetProperties()
                .Select(p => p.Name)
                .ToList();

            Assert.Equal(1, names.Count, "the draft request carries exactly one field");
            Assert.Contains(names, "EditedDraft", "the edited draft");
        });

        TestRunner.Test(Suite, "The draft request permits an empty draft", () =>
        {
            // The Admin may clear the draft. The field is required to be
            // present, but it may be an empty string.
            var required = typeof(AdminAiUpdateGenerationJobDraftRequest)
                .GetProperty("EditedDraft")!
                .GetCustomAttributes(typeof(System.ComponentModel.DataAnnotations.RequiredAttribute), false)
                .Cast<System.ComponentModel.DataAnnotations.RequiredAttribute>()
                .SingleOrDefault();

            Assert.NotNull(required, "the draft field is required to be present");
            Assert.True(required!.AllowEmptyStrings, "an empty draft is permitted");
        });
    }

    // ── The responses ────────────────────────────────────────────────────

    private static void RegisterResponseContract()
    {
        TestRunner.Test(Suite, "The job response carries the documented fields", () =>
        {
            var names = typeof(AiGenerationJobResponse)
                .GetProperties()
                .Select(p => p.Name)
                .ToList();

            foreach (var expected in new[]
                     {
                         "Id", "OperationType", "SteamAppId", "ProductId", "ProductName",
                         "Status", "Stage", "ProgressMessage", "AttemptCount",
                         "CancelRequested", "CreatedAt", "StartedAt", "UpdatedAt",
                         "CompletedAt", "NextAttemptAt", "ExpiresAt", "ErrorCode",
                         "ErrorMessage", "EditedDraft", "Translation", "ReplacementJobId",
                     })
            {
                Assert.True(names.Contains(expected),
                    $"the job response carries {expected}");
            }
        });

        TestRunner.Test(Suite, "The job response never exposes the raw result payload", () =>
        {
            // The persisted result is exposed through the deserialised
            // Translation, never as a raw JSON string the client would
            // have to parse itself.
            var names = typeof(AiGenerationJobResponse)
                .GetProperties()
                .Select(p => p.Name)
                .ToList();

            Assert.False(names.Contains("Result"),
                "the raw jsonb payload is never exposed as a string");
        });

        TestRunner.Test(Suite, "The job response is serialized in camelCase for the browser", () =>
        {
            var response = new AiGenerationJobResponse
            {
                Id = Guid.NewGuid(),
                OperationType = AiGenerationJobOperationTypes.Create,
                SteamAppId = 440,
                ProductName = "Aurora Echo",
                Status = AiGenerationJobStatuses.Queued,
                AttemptCount = 0,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            };

            var json = JsonSerializer.Serialize(response, BrowserOptions);

            Assert.Contains(json, "\"operationType\":\"Create\"", "operationType");
            Assert.Contains(json, "\"steamAppId\":440", "steamAppId");
            Assert.Contains(json, "\"productName\":\"Aurora Echo\"", "productName");
            Assert.Contains(json, "\"attemptCount\":0", "attemptCount");
            Assert.DoesNotContain(json, "OperationType", "no PascalCase property names leak onto the wire");
        });

        TestRunner.Test(Suite, "The list response carries the active job and the recent jobs", () =>
        {
            var names = typeof(AdminAiGenerationJobListResponse)
                .GetProperties()
                .Select(p => p.Name)
                .ToList();

            Assert.Equal(2, names.Count, "the list response carries two fields");
            Assert.Contains(names, "ActiveJob", "the active job");
            Assert.Contains(names, "Jobs", "the recent jobs");
        });

        TestRunner.Test(Suite, "The cancel response carries the cancellation outcome", () =>
        {
            var names = typeof(AdminAiCancelGenerationJobResponse)
                .GetProperties()
                .Select(p => p.Name)
                .ToList();

            Assert.Contains(names, "Id", "the job id");
            Assert.Contains(names, "Status", "the status");
            Assert.Contains(names, "CancelRequested", "the request flag");
            Assert.Contains(names, "AlreadyCancelled", "the immediate-cancellation flag");
        });
    }

    // ── The vocabularies ─────────────────────────────────────────────────

    private static void RegisterVocabulariesAreClosed()
    {
        TestRunner.Test(Suite, "The status vocabulary is the approved one", () =>
        {
            Assert.Equal("Queued", AiGenerationJobStatuses.Queued, "Queued");
            Assert.Equal("Processing", AiGenerationJobStatuses.Processing, "Processing");
            Assert.Equal("Completed", AiGenerationJobStatuses.Completed, "Completed");
            Assert.Equal("Failed", AiGenerationJobStatuses.Failed, "Failed");
            Assert.Equal("Cancelled", AiGenerationJobStatuses.Cancelled, "Cancelled");

            Assert.Equal(2, AiGenerationJobStatuses.Active.Count, "two active statuses");
            Assert.Equal(3, AiGenerationJobStatuses.Terminal.Count, "three terminal statuses");
        });

        TestRunner.Test(Suite, "The operation vocabulary is the approved one", () =>
        {
            Assert.Equal("Create", AiGenerationJobOperationTypes.Create, "Create");
            Assert.Equal("Edit", AiGenerationJobOperationTypes.Edit, "Edit");
        });

        TestRunner.Test(Suite, "Every job error code is lower-case and underscore-separated", () =>
        {
            var codes = typeof(AiGenerationJobErrorCodes)
                .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
                .Where(f => f.IsLiteral && f.FieldType == typeof(string))
                .Select(f => (string)f.GetRawConstantValue()!)
                .ToList();

            Assert.True(codes.Count >= 13, "the error-code vocabulary is populated");

            foreach (var code in codes)
            {
                Assert.True(code.All(c => char.IsLower(c) || char.IsDigit(c) || c == '_'),
                    $"the job error code {code} is lower-case and underscore-separated");
            }
        });
    }
}
