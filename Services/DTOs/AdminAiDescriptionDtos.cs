using System.ComponentModel.DataAnnotations;

namespace Services.DTOs;

// ─────────────────────────────────────────────────────────────────────────────
// .NET-side request/response DTOs for the admin "generate description" route.
//
// These mirror the Python FastAPI translation contract in HotWaterGas_AI
// (app/schemas/description.py).
//
// The response is a **translation**, not a structured draft. It has no
// top-level "status", no conflicts, and no correction-attempt log; and it
// has two blocks a draft-shaped contract does not have at all:
//   * the description-source metadata (which Steam fields were
//     translated, whether the source was truncated, whether the source
//     carried enough material), and
//   * the warning collection (stable codes with severities).
//
// The description is unverified *by construction*, which is a stronger
// statement than "this particular field was not checked".
//
// Nothing in this file is persisted. The response carries transient AI
// metadata (verification states, evidence, warnings, model info) that
// has no home in the product schema and must never be written to the
// database.
//
// JSON NAMING: the Python service speaks snake_case on the wire. Both
// directions are serialized/deserialized with JsonNamingPolicy.SnakeCaseLower
// by the service that owns the HttpClient (ProductAiDescriptionService).
// The property names below are written in PascalCase so they follow the
// C# conventions used across the rest of this codebase.
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>
/// The literal status values the Python contract uses.
/// </summary>
/// <remarks>
/// Plain strings rather than C# enums: a consumer that binds an unknown
/// value to an enum either throws or silently maps to a default, and both
/// would turn a forward-compatible upstream extension into a data-loss bug.
/// </remarks>
public static class AiStatuses
{
    /// <summary>Field verification: the value exists but was never checked.</summary>
    public const string Unverified = "unverified";

    /// <summary>Field verification: nothing is known.</summary>
    public const string Unknown = "unknown";

    /// <summary>Field verification: the value was checked against evidence.</summary>
    public const string Verified = "verified";

    /// <summary>Field verification: sources disagree; no winner was selected.</summary>
    public const string Conflicting = "conflicting";

    /// <summary>Evidence source: a fact retrieved from the Steam store.</summary>
    public const string SourceSteam = "steam";

    /// <summary>Evidence source: the origin is not established.</summary>
    public const string SourceUnknown = "unknown";

    /// <summary>Warning severity: something to know, but the result stands.</summary>
    public const string SeverityInfo = "info";

    /// <summary>Warning severity: something that materially limits the result.</summary>
    public const string SeverityWarning = "warning";
}

/// <summary>
/// The stable warning codes the Python contract can emit.
/// </summary>
/// <remarks>
/// These are the contract's own codes. The .NET layer passes them
/// through verbatim so a consumer can branch on them; it never invents
/// a code and never rewrites one.
/// </remarks>
public static class AiWarningCodes
{
    /// <summary>
    /// The English source was longer than the source budget, so only the
    /// blocks that fitted were translated. The translation is partial.
    /// </summary>
    public const string SourceTruncated = "source_truncated";

    /// <summary>
    /// The selected English source carried less material than the target
    /// range needs. A statement about the **source**, measured on the
    /// source blocks and never on the model's output.
    /// </summary>
    public const string SourceInsufficient = "source_insufficient";

    /// <summary>
    /// The translated text is shorter than the soft target range. A
    /// statement about the **output**, independent of the source.
    /// </summary>
    public const string TranslationBelowTarget = "translation_below_target";

    /// <summary>
    /// At least one source block did not fit inside the source budget.
    /// </summary>
    public const string SourceBlockDropped = "source_block_dropped";

    /// <summary>
    /// The translation exceeded the hard ceiling and the call failed.
    /// </summary>
    public const string DescriptionOverCeiling = "description_over_ceiling";

    /// <summary>
    /// The translated text does not look sufficiently Vietnamese. A
    /// statement about the **output**, measured on the text itself. The
    /// translation is still delivered unchanged; the warning only asks
    /// the administrator to review it.
    /// </summary>
    public const string OutputLanguageUnverified = "output_language_unverified";

    /// <summary>
    /// The translated text shows substantial mechanical repetition:
    /// near-duplicate sentences, repeated phrase patterns, or a passage
    /// copied verbatim from the English source. A statement about the
    /// **output**. The text is still delivered unchanged.
    /// </summary>
    public const string OutputRepetitionDetected = "output_repetition_detected";
}

// ─────────────────────────────────────────────────────────────────────────────
// Request (admin → .NET → Python)
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>
/// The upstream generation request — the product name of record and the
/// asserted Steam App ID.
/// </summary>
/// <remarks>
/// <para>
/// <b>This used to be the synchronous controller's request.</b> The
/// synchronous route is gone, and with it the browser-facing request DTO
/// that drove it. What remains here is the <b>internal</b> request the
/// worker hands to the upstream call: the same two fields, in the same
/// shape, but no longer a browser contract.
/// </para>
/// <para>
/// The browser-facing creation contract is
/// <see cref="AdminAiCreateGenerationJobRequest"/>, which carries the
/// operation type and the target product as well. The browser's job
/// request is never serialised to the wire in this shape — the browser
/// talks to the job API, and the job row is what the worker reads.
/// </para>
/// <para>
/// <b>The Python-facing serialization contract is unchanged.</b> The
/// property names are still <c>product_name</c> and <c>steam_app_id</c> on
/// the wire, because the same
/// <see cref="System.Text.Json.JsonSerializerOptions"/> with
/// <c>SnakeCaseLower</c> is used to serialise this type to the Python
/// service.
/// </para>
/// <para>
/// The Steam App ID is <b>asserted by the caller</b>. It is never
/// inferred from the product name: an inferred App ID would silently
/// attach another game's description to this product.
/// </para>
/// </remarks>
public class AdminAiGenerateDescriptionRequest
{
    /// <summary>
    /// Product's official name. Required. Python limit: 1–200 characters.
    /// </summary>
    [Required(AllowEmptyStrings = false)]
    [StringLength(AiLimits.MaxProductNameLength, MinimumLength = 1)]
    public string ProductName { get; set; } = string.Empty;

    /// <summary>
    /// Optional Steam App ID. Transient: it is never persisted by the
    /// upstream integration. Python validates it as an integer in the
    /// range 1–2,147,483,647.
    /// </summary>
    public int? SteamAppId { get; set; }
}

/// <summary>
/// The literal limits enforced by the Python contract.
/// </summary>
/// <remarks>
/// These mirror the constants in <c>HotWaterGas_AI/app/config.py</c>. They
/// are duplicated here so the .NET layer can reject an oversized payload
/// with an actionable HTTP 400 before spending an upstream round-trip on
/// a request that is certain to fail.
/// </remarks>
public static class AiLimits
{
    /// <summary>Maximum length of <c>product_name</c>.</summary>
    public const int MaxProductNameLength = 200;

    /// <summary>
    /// Maximum size, in UTF-8 bytes, of the serialised request. The
    /// Python service refuses a larger payload with HTTP 413.
    /// </summary>
    public const int MaxRequestBytes = 8192;

    /// <summary>Lowest accepted Steam App ID.</summary>
    public const int MinSteamAppId = 1;

    /// <summary>Highest accepted Steam App ID.</summary>
    public const int MaxSteamAppId = 2_147_483_647;
}

// ─────────────────────────────────────────────────────────────────────────────
// Shared error messages
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>
/// The canned, sanitised messages used by the AI integration.
/// </summary>
/// <remarks>
/// These strings are the <b>only</b> text this path ever returns to a
/// client on a failure. They deliberately carry no upstream detail, no
/// host, no port, no token, and no exception text.
/// </remarks>
public static class AiErrorMessages
{
    /// <summary>The feature is switched off.</summary>
    public const string FeatureDisabled =
        "AI description translation is currently disabled.";

    /// <summary>The feature is enabled but not configured correctly.</summary>
    public const string NotConfigured =
        "AI description translation service is not configured.";

    /// <summary>The admin-supplied request failed validation.</summary>
    public const string InvalidRequest =
        "The AI description translation request is invalid.";

    /// <summary>The Python service could not be reached.</summary>
    public const string UpstreamUnreachable =
        "AI description translation service is currently unreachable. Please try again later.";

    /// <summary>The Python service did not answer in time.</summary>
    public const string UpstreamTimeout =
        "AI description translation service timed out. Please try again later.";

    /// <summary>The Python service is rate-limiting requests.</summary>
    public const string UpstreamRateLimited =
        "AI description translation service is currently busy. Please try again later.";

    /// <summary>The Python service is unavailable.</summary>
    public const string UpstreamUnavailable =
        "AI description translation service is currently unavailable. Please try again later.";

    /// <summary>The Python service returned something unusable.</summary>
    public const string UpstreamInvalid =
        "AI description translation service returned an invalid response.";

    /// <summary>
    /// The provider answered, but its answer could not be turned into a
    /// description.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the Admin-facing message for the Python
    /// <c>invalid_provider_output</c> condition: the local model
    /// responded, but the response was malformed, incomplete or
    /// otherwise unusable.
    /// </para>
    /// <para>
    /// It deliberately does <b>not</b> say the service is unavailable.
    /// The service was available and answered — the <i>content</i> of
    /// one answer was unusable — and telling the Admin that the service
    /// is "currently unavailable" describes a temporary outage that was
    /// never observed. It also does not blame Steam, which was not
    /// involved.
    /// </para>
    /// <para>
    /// The message names no provider internal, no model output, no stack
    /// trace and no diagnostic detail. The stable machine-readable code
    /// (<c>upstream_invalid_response</c>) carries the classification;
    /// this sentence carries only what the Admin can act on.
    /// </para>
    /// </remarks>
    public const string UpstreamInvalidOutput =
        "The AI returned an invalid or incomplete response. Please try again.";

    /// <summary>The supplied Steam App ID does not match the product.</summary>
    public const string UpstreamIdentityMismatch =
        "The supplied Steam App ID does not match the product. Please check it and try again.";

    /// <summary>The Steam app could not be retrieved, or published no description.</summary>
    public const string UpstreamRetrievalFailed =
        "The Steam description could not be retrieved for this App ID. Please check it and try again.";

    /// <summary>
    /// The Steam app resolved but published no description to translate.
    /// </summary>
    /// <remarks>
    /// A permanent condition, distinct from an upstream outage: the Steam
    /// store answered, the App ID resolved and the identity check passed,
    /// but the app has no description text. The message therefore names
    /// the real cause instead of telling the admin to try again later.
    /// </remarks>
    public const string SteamNoDescription =
        "This Steam app does not publish a description that can be translated. " +
        "Please choose a different App ID.";

    /// <summary>The request exceeded the upstream size limit.</summary>
    public const string UpstreamRequestTooLarge =
        "The request is too large to process. Please shorten the supplied text.";

    /// <summary>
    /// The generation was cancelled before it produced a result.
    /// </summary>
    /// <remarks>
    /// The message deliberately does <b>not</b> blame the upstream and
    /// does <b>not</b> tell the administrator to try again: the
    /// generation was abandoned on purpose, and retrying is a decision
    /// the administrator makes, not something the message should push
    /// them into.
    /// </remarks>
    public const string GenerationCancelled =
        "The generation was cancelled before it produced a description.";
}

// ─────────────────────────────────────────────────────────────────────────────
// Error envelope (Python → .NET)
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>
/// The canonical error envelope returned by the Python service on any
/// non-2xx status.
/// </summary>
/// <remarks>
/// Documented as <c>{"code": "...", "message": "..."}</c>. This is the
/// canonical error envelope for the AI integration.
/// </remarks>
public class AiErrorEnvelope
{
    /// <summary>The machine-readable error code, for example <c>generation_disabled</c>.</summary>
    public string? Code { get; set; }

    /// <summary>
    /// The public message. Read for classification and logging only —
    /// it is never echoed back to the admin.
    /// </summary>
    public string? Message { get; set; }
}

// ─────────────────────────────────────────────────────────────────────────────
// Response (Python → .NET → admin)
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>
/// The translation result returned by the Python service.
/// </summary>
/// <remarks>
/// <para>
/// This is a **translation**, never a verified fact set. The translated
/// description is unverified by construction: the service translates,
/// it does not check. The deterministic Steam facts (release date,
/// platforms, Windows requirements) carry their own verification
/// states, each carrying its own verification state.
/// </para>
/// <para>
/// None of this is persisted. The caller presents it to an administrator
/// for review and decides what, if anything, to apply to a product.
/// </para>
/// </remarks>
public class AiDescriptionTranslationResponse
{
    /// <summary>Contract version tag. Currently <c>"3"</c>.</summary>
    public string SchemaVersion { get; set; } = string.Empty;

    /// <summary>
    /// The product name of record for this draft.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The name is the **source identity** of the draft: the name the
    /// generation was made for. For a <c>Create</c> job it is the exact
    /// title of the Steam game the administrator explicitly selected.
    /// </para>
    /// <para>
    /// It is written by the worker when the generation succeeds, so it
    /// travels with the translated description inside the draft's own
    /// payload. That is what makes the name and the description one
    /// indivisible snapshot: they cannot describe two different games,
    /// and the name survives a refresh, a navigation, or a logout and a
    /// later login, because it is persisted with the draft rather than
    /// held in the browser's memory.
    /// </para>
    /// <para>
    /// The property is <b>optional</b>. A draft persisted before this
    /// field existed carries no name, and it deserialises to
    /// <c>null</c> — such a draft still restores, and no name is
    /// invented for it.
    /// </para>
    /// </remarks>
    public string? ProductName { get; set; }

    /// <summary>The translated Vietnamese description text and its metadata.</summary>
    public AiTranslatedDescriptionDto Description { get; set; } = new();

    /// <summary>The release date, when known.</summary>
    public AiReleaseDateDto ReleaseDate { get; set; } = new();

    /// <summary>The supported platforms, when known.</summary>
    public AiPlatformsDto Platforms { get; set; } = new();

    /// <summary>The minimum and recommended Windows/PC requirements.</summary>
    public AiSystemRequirementsDto SystemRequirements { get; set; } = new();

    /// <summary>What the description source contributed.</summary>
    public AiDescriptionSourceDto DescriptionSource { get; set; } = new();

    /// <summary>Admin-facing warnings, each with a stable code and a severity.</summary>
    public List<AiWarningDto> Warnings { get; set; } = new();

    /// <summary>The provenance index. A field's evidence ids point into it.</summary>
    public List<AiEvidenceDto> Evidence { get; set; } = new();

    /// <summary>Which model produced the translation, and how it behaved.</summary>
    public AiModelMetadataDto Model { get; set; } = new();

    /// <summary>ISO-8601 timestamp of the Steam retrieval.</summary>
    public string? RetrievedAt { get; set; }
}

/// <summary>
/// The translated description text plus its server-owned metadata.
/// </summary>
public class AiTranslatedDescriptionDto
{
    /// <summary>The translated prose. Never presented as a verified fact.</summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>The description language. Defaults upstream to <c>"vi"</c>.</summary>
    public string Language { get; set; } = string.Empty;

    /// <summary>
    /// The whitespace-token count of <see cref="Text"/>. Server-owned: the
    /// model never authors it. For Vietnamese this counts syllables, which
    /// is the established behaviour of this codebase.
    /// </summary>
    public int WordCount { get; set; }

    /// <summary>
    /// Whether the word count sits inside the soft target range
    /// (500–600). Informational only: a translation outside the range is
    /// still a faithful translation.
    /// </summary>
    public bool WithinTargetRange { get; set; }

    /// <summary>
    /// The field-level verification state. Always <c>unverified</c> in this
    /// contract: a translation is not a checked fact.
    /// </summary>
    public AiVerificationDto Verification { get; set; } = new();

    /// <summary>Ids of the evidence entries backing this field.</summary>
    public List<string> EvidenceIds { get; set; } = new();
}

/// <summary>
/// The verification state of a single field.
/// </summary>
public class AiVerificationDto
{
    /// <summary>
    /// One of <c>unverified</c>, <c>verified</c>, <c>conflicting</c> or
    /// <c>unknown</c>. A value that is absent upstream is preserved as an
    /// empty string rather than defaulted to a fabricated status.
    /// </summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>Free-form note about the verification state. Never a fact.</summary>
    public string? Note { get; set; }

    /// <summary>
    /// ISO-8601 UTC timestamp of the last verification attempt, with an
    /// explicit UTC indicator. Set only by the service, and only when a
    /// deterministic check actually ran.
    /// </summary>
    public string? CheckedAt { get; set; }
}

/// <summary>
/// A release date and its verification state.
/// </summary>
public class AiReleaseDateDto
{
    /// <summary>ISO-8601 date (<c>YYYY-MM-DD</c>), or null when unknown.</summary>
    public string? Value { get; set; }

    /// <summary>The field-level verification state.</summary>
    public AiVerificationDto Verification { get; set; } = new();

    /// <summary>Ids of the evidence entries backing this field.</summary>
    public List<string> EvidenceIds { get; set; } = new();
}

/// <summary>
/// The supported platforms and their verification state.
/// </summary>
/// <remarks>
/// <see cref="Values"/> is deliberately kept as a <b>list</b>. The
/// persisted product field is a single string, but the conversion is a
/// presentation decision made when an administrator explicitly applies a
/// value — it must not happen here, where it would silently discard
/// every platform but one.
/// </remarks>
public class AiPlatformsDto
{
    /// <summary>
    /// Platform names. An empty list means "not known" — it does not mean
    /// "no platforms".
    /// </summary>
    public List<string> Values { get; set; } = new();

    /// <summary>The field-level verification state.</summary>
    public AiVerificationDto Verification { get; set; } = new();

    /// <summary>Ids of the evidence entries backing this field.</summary>
    public List<string> EvidenceIds { get; set; } = new();
}

/// <summary>
/// The minimum and recommended Windows/PC requirements.
/// </summary>
/// <remarks>
/// The contract carries the **PC** tier only. Steam's macOS and
/// Linux requirements are never mapped, so they can never appear here.
/// </remarks>
public class AiSystemRequirementsDto
{
    /// <summary>The minimum tier.</summary>
    public AiRequirementTierDto Minimum { get; set; } = new();

    /// <summary>The recommended tier.</summary>
    public AiRequirementTierDto Recommended { get; set; } = new();
}

/// <summary>
/// One requirement tier, with six independently modelled fields.
/// </summary>
public class AiRequirementTierDto
{
    /// <summary>Operating system requirement.</summary>
    public AiRequirementFieldDto Os { get; set; } = new();

    /// <summary>Processor requirement.</summary>
    public AiRequirementFieldDto Processor { get; set; } = new();

    /// <summary>Memory requirement.</summary>
    public AiRequirementFieldDto Memory { get; set; } = new();

    /// <summary>Graphics requirement.</summary>
    public AiRequirementFieldDto Graphics { get; set; } = new();

    /// <summary>Storage requirement.</summary>
    public AiRequirementFieldDto Storage { get; set; } = new();

    /// <summary>Free-form notes. Never presented as a verified fact.</summary>
    public AiRequirementFieldDto Notes { get; set; } = new();
}

/// <summary>
/// One independently modelled system-requirement field.
/// </summary>
public class AiRequirementFieldDto
{
    /// <summary>The requirement value, or null when unknown.</summary>
    public string? Value { get; set; }

    /// <summary>The field-level verification state.</summary>
    public AiVerificationDto Verification { get; set; } = new();

    /// <summary>Ids of the evidence entries backing this field.</summary>
    public List<string> EvidenceIds { get; set; } = new();
}

/// <summary>
/// What the description source contributed to the translation.
/// </summary>
/// <remarks>
/// The block is service-owned: it describes the input the model was
/// shown, not anything the model produced.
/// </remarks>
public class AiDescriptionSourceDto
{
    /// <summary>
    /// The Steam field the primary blocks came from
    /// (<c>detailed_description</c>, or <c>about_the_game</c> when the
    /// detailed description was absent). Null when no source carried any
    /// content.
    /// </summary>
    public string? PrimaryField { get; set; }

    /// <summary>
    /// The Steam fields that contributed additional blocks, for example
    /// <c>about_the_game</c> or <c>short_description</c>.
    /// </summary>
    public List<string> SupplementaryFields { get; set; } = new();

    /// <summary>
    /// The Steam fields that were consulted but contributed nothing,
    /// because their content was already present.
    /// </summary>
    public List<string> SkippedFields { get; set; } = new();

    /// <summary>The number of blocks that were translated.</summary>
    public int BlockCount { get; set; }

    /// <summary>The size of the translated source, in UTF-8 bytes.</summary>
    public int SourceBytes { get; set; }

    /// <summary>
    /// The size of every parsed block, before the source budget was
    /// applied. A value larger than <see cref="SourceBytes"/> means
    /// blocks were dropped.
    /// </summary>
    public int TotalSourceBytes { get; set; }

    /// <summary>
    /// True when the source budget dropped at least one block. The
    /// translation is then a <b>partial</b> translation of the Steam
    /// description.
    /// </summary>
    public bool Truncated { get; set; }

    /// <summary>The number of blocks the source budget dropped.</summary>
    public int DroppedBlocks { get; set; }

    /// <summary>
    /// The number of whitespace-separated tokens in the English source
    /// that was shown to the model. A <b>source</b> measurement: it says
    /// nothing about how long the translation is.
    /// </summary>
    public int SourceTokenCount { get; set; }

    /// <summary>
    /// Whether the selected source carried enough material to reasonably
    /// support the target length. Determined from the source blocks
    /// alone — a short translation does not make the source insufficient.
    /// </summary>
    public bool SourceSufficient { get; set; }

    /// <summary>
    /// The threshold the source token count was compared against. Zero
    /// means the assessment was not performed.
    /// </summary>
    public int MinSourceTokens { get; set; }
}

/// <summary>
/// One admin-facing warning about the translation's inputs or output.
/// </summary>
public class AiWarningDto
{
    /// <summary>
    /// The stable machine-readable code, for example
    /// <c>source_truncated</c>. Passed through verbatim from the upstream.
    /// </summary>
    public string Code { get; set; } = string.Empty;

    /// <summary>
    /// The severity: <c>info</c> or <c>warning</c>.
    /// </summary>
    public string Severity { get; set; } = string.Empty;

    /// <summary>The human-readable explanation.</summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>
    /// The dotted path of the field the warning is about, for example
    /// <c>description</c> or <c>description_source</c>.
    /// </summary>
    public string? FieldPath { get; set; }
}

/// <summary>
/// A provenance entry. A field's evidence ids point into this index.
/// </summary>
public class AiEvidenceDto
{
    /// <summary>The identifier a field cites to justify its value.</summary>
    public string EvidenceId { get; set; } = string.Empty;

    /// <summary>
    /// The dotted response field path this record supports, for example
    /// <c>system_requirements.minimum.os</c>.
    /// </summary>
    public string? FieldPath { get; set; }

    /// <summary>
    /// Where the evidence came from: <c>steam</c> or <c>unknown</c>.
    /// </summary>
    public string SourceType { get; set; } = AiStatuses.SourceUnknown;

    /// <summary>Locator of the evidence (URL, app id, manual reference).</summary>
    public string? SourceRef { get; set; }

    /// <summary>
    /// The path of the field <b>inside the source</b> the record was read
    /// from, for example <c>release_date.date</c>.
    /// </summary>
    public string? SourceField { get; set; }

    /// <summary>ISO-8601 timestamp of when the evidence was obtained.</summary>
    public string? RetrievedAt { get; set; }

    /// <summary>Verbatim excerpt backing the evidence entry.</summary>
    public string? Excerpt { get; set; }

    /// <summary>
    /// Whether the source value was longer than the contract's field limit
    /// and was therefore shortened before it was recorded.
    /// </summary>
    public bool Truncated { get; set; }
}

/// <summary>
/// Which model produced the translation, and how it behaved.
/// </summary>
public class AiModelMetadataDto
{
    /// <summary>The provider that served the request.</summary>
    public string Provider { get; set; } = string.Empty;

    /// <summary>The model identifier.</summary>
    public string ModelId { get; set; } = string.Empty;

    /// <summary>The prompt template version.</summary>
    public string PromptVersion { get; set; } = string.Empty;

    /// <summary>How long the generation took, in milliseconds.</summary>
    public int? DurationMs { get; set; }

    /// <summary>The provider's finish reason.</summary>
    public string? FinishReason { get; set; }

    /// <summary>ISO-8601 timestamp of when the translation was generated.</summary>
    public string? GeneratedAt { get; set; }
}
