using Services.DTOs;

namespace Services.Interfaces;

/// <summary>
/// The upstream AI capability the asynchronous worker needs.
/// </summary>
/// <remarks>
/// <para>
/// <b>This replaces the retired synchronous-controller contract.</b> The
/// former <c>IProductAiDescriptionService</c> existed only for the
/// synchronous generation controller, and it went with that controller.
/// The upstream integration itself is <b>preserved</b> — the worker still
/// needs it — so the capability it exposes now lives here, under a name
/// that describes what it is for rather than what used to call it.
/// </para>
/// <para>
/// The implementation — <see cref="Services.Implementations.ProductAiDescriptionService"/>
/// — is unchanged in its upstream-call behaviour, its deadline race and
/// its Python-facing serialization contract. Only the <b>purpose</b> of
/// the contract changed: it is now a worker-facing capability, not an
/// HTTP request handler's dependency.
/// </para>
/// <para>
/// The contract has exactly two members, and they are deliberately
/// different in kind:
/// </para>
/// <list type="bullet">
///   <item><description>
///   <see cref="GenerateDescriptionAsync"/> performs the upstream call.
///   It is the HTTP path, and only the worker calls it — never an HTTP
///   request handler.
///   </description></item>
///   <item><description>
///   <see cref="ClassifyFailure"/> is <b>HTTP-free</b>: it performs no I/O
///   and makes no network call. It classifies a failure the caller
///   already observed into a stable job error code and an explicit
///   retryable flag. This is what lets the worker classify a transport
///   failure — one the worker itself observed — identically to one the
///   upstream reported in its error envelope.
///   </description></item>
/// </list>
/// <para>
/// The classification is exposed on the contract rather than only as a
/// static helper so that the worker can be given the classification
/// through its constructor and so the behaviour can be substituted in a
/// test.
/// </para>
/// </remarks>
public interface IProductAiDescriptionGenerator
{
    /// <summary>
    /// Translate the English Steam description for the asserted App ID
    /// into Vietnamese.
    /// </summary>
    /// <param name="request">
    /// The product name of record and the Steam App ID to translate. The
    /// App ID is asserted by the caller; it is never inferred from the
    /// name.
    /// </param>
    /// <param name="cancellationToken">
    /// The caller's cancellation token. The worker passes its own drain
    /// token here — never the host's <c>stoppingToken</c> — so that a
    /// user-requested cancellation never aborts the upstream call.
    /// </param>
    /// <exception cref="Services.Implementations.ApiException">
    /// Thrown with a sanitised message and a stable HTTP status code for
    /// every documented failure mode.
    /// </exception>
    Task<AiDescriptionTranslationResponse> GenerateDescriptionAsync(
        AdminAiGenerateDescriptionRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Classify an upstream failure into a stable job error code and an
    /// explicit retryable flag.
    /// </summary>
    /// <param name="status">The upstream HTTP status.</param>
    /// <param name="envelopeCode">
    /// The Python error envelope's <c>code</c>, or <c>null</c> when it is
    /// unavailable. A <c>null</c> code is not an error: the status alone is
    /// then used as the discriminator.
    /// </param>
    /// <returns>The classification.</returns>
    /// <remarks>
    /// This method performs <b>no I/O</b>. It is the reusable,
    /// HTTP-free classification helper: the worker can call it for a
    /// failure it observed itself, without making an HTTP call to ask how
    /// to classify it.
    /// <para>
    /// The envelope's <c>code</c> is the discriminator, not the HTTP
    /// status. Several distinct Python conditions share a status — a
    /// permanent configuration failure and a transient provider failure
    /// both arrive as 502 — so only the code can tell them apart.
    /// </para>
    /// </remarks>
    AiUpstreamFailure ClassifyFailure(int status, string? envelopeCode);
}
