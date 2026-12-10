namespace Services.DTOs;

/// <summary>
/// <b>Transitional compatibility alias: the legacy section name holder.</b>
/// </summary>
/// <remarks>
/// <para>
/// The canonical configuration model for the shared AI service connection
/// is <see cref="ProductAiDescriptionOptions"/>, bound from the
/// <c>Ai:Service</c> section. This type is retained only so that the
/// transitional <c>Ai:DescriptionV2</c> section continues to have a
/// single, authoritative name; it is <b>not</b> a second configuration
/// model and it is <b>not</b> registered independently.
/// </para>
/// <para>
/// All of the settings — <see cref="ProductAiDescriptionOptions.Enabled"/>,
/// <see cref="ProductAiDescriptionOptions.BaseUrl"/>,
/// <see cref="ProductAiDescriptionOptions.InternalToken"/> and
/// <see cref="ProductAiDescriptionOptions.TimeoutSeconds"/> — are the
/// neutral ones, inherited unchanged, with the same defaults and the same
/// bounded <see cref="ProductAiDescriptionOptions.EffectiveTimeoutSeconds"/>
/// behaviour.
/// </para>
/// <para>
/// <b>Why the legacy section name is kept.</b> The
/// <c>Ai:DescriptionV2</c> section is still read during the migration, as
/// a fallback for the canonical <c>Ai:Service</c> section. The resolution
/// is deterministic and per setting, and it is implemented in exactly one
/// place: <see cref="ProductAiDescriptionOptionsSetup"/>.
/// </para>
/// <para>
/// <b>What it contributes.</b> Only the <b>connection</b> values — the
/// base URL and the token — because those are properties of the
/// connection. The section's <c>Enabled</c> flag and its
/// <c>TimeoutSeconds</c> are deliberately NOT consulted: they are a
/// feature switch and a feature budget, and letting a legacy section
/// turn the current path on, or set its budget, would couple two
/// independent feature slices together.
/// </para>
/// <para>
/// <b>This alias is transitional.</b> The implementation that used to
/// read this section has been retired, but the section itself is still
/// read for its connection values so that an unmigrated deployment keeps
/// working. It must not become a permanent reason to keep the previous
/// configuration shape: the goal is one options class, one canonical
/// configuration section, and one AI implementation. It is removed once a
/// deployment migration has been explicitly verified.
/// </para>
/// </remarks>
public class ProductAiDescriptionV2Options : ProductAiDescriptionOptions
{
    /// <summary>
    /// The legacy configuration section this type stands for. It is a
    /// fallback for <see cref="ProductAiDescriptionOptions.SectionName"/>,
    /// never a replacement for it.
    /// </summary>
    public new const string SectionName = "Ai:DescriptionV2";
}
