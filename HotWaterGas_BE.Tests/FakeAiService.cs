using Services.DTOs;
using Services.Interfaces;

namespace HotWaterGas_BE.Tests;

/// <summary>
/// A recording stand-in for <see cref="IProductAiDescriptionGenerator"/>.
/// </summary>
/// <remarks>
/// It never contacts anything. It records what it was asked to do, so a
/// test can assert exactly when the upstream service was reached and
/// what payload it received.
/// </remarks>
public sealed class FakeAiDescriptionService : IProductAiDescriptionGenerator
{
    /// <summary>The requests the service was asked to handle.</summary>
    public List<AdminAiGenerateDescriptionRequest> Requests { get; } = new();

    /// <summary>How many times the service was invoked.</summary>
    public int CallCount => Requests.Count;

    /// <summary>The response to return. Ignored when <see cref="ExceptionToThrow"/> is set.</summary>
    public AiDescriptionTranslationResponse Response { get; set; } = new();

    /// <summary>When set, the service throws this instead of returning.</summary>
    public Exception? ExceptionToThrow { get; set; }

    /// <summary>The cancellation token the caller supplied, if any.</summary>
    public CancellationToken LastCancellationToken { get; private set; }

    /// <summary>
    /// The classification the service returns. When <c>null</c>, the real
    /// classifier is used.
    /// </summary>
    public AiUpstreamFailure? ClassificationToReturn { get; set; }

    public Task<AiDescriptionTranslationResponse> GenerateDescriptionAsync(
        AdminAiGenerateDescriptionRequest request,
        CancellationToken cancellationToken = default)
    {
        Requests.Add(request);
        LastCancellationToken = cancellationToken;

        if (ExceptionToThrow is not null)
        {
            throw ExceptionToThrow;
        }

        return Task.FromResult(Response);
    }

    public AiUpstreamFailure ClassifyFailure(int status, string? envelopeCode) =>
        ClassificationToReturn
        ?? AiUpstreamFailureClassifier.ClassifyFromCode(status, envelopeCode);
}
