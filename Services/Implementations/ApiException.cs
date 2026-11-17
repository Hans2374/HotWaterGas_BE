namespace Services.Implementations;

/// <summary>
/// A controlled, sanitised failure raised by a service.
/// </summary>
/// <remarks>
/// <para>
/// The status code and the message are the public contract: the message
/// is always one of the canned strings in
/// <see cref="Services.DTOs.AiErrorMessages"/>, and never carries a
/// hostname, a port, a token, an upstream body or exception text.
/// </para>
/// <para>
/// <b>The optional classification.</b> <see cref="ErrorCode"/> and
/// <see cref="IsRetryable"/> carry the job-level classification of the
/// failure, when the throwing service has one. They exist because a
/// status alone cannot distinguish a permanent configuration failure from
/// a transient provider failure — several distinct upstream conditions
/// share a status — and because the asynchronous worker has to decide
/// whether a failed job may be retried.
/// </para>
/// <para>
/// The values are drawn from
/// <see cref="Services.DTOs.AiGenerationJobErrorCodes"/> and are produced
/// by <see cref="Services.DTOs.AiUpstreamFailureClassifier"/>. A caller
/// that does not need them may ignore both; a caller that must classify a
/// failure reads them here rather than re-deriving it from the status.
/// </para>
/// </remarks>
public class ApiException : Exception
{
    /// <summary>
    /// Construct a failure with no job-level classification.
    /// </summary>
    /// <param name="statusCode">The HTTP status the failure maps to.</param>
    /// <param name="message">The sanitised, Admin-facing message.</param>
    public ApiException(int statusCode, string message)
        : this(statusCode, message, errorCode: null, isRetryable: null)
    {
    }

    /// <summary>
    /// Construct a failure with a job-level classification.
    /// </summary>
    /// <param name="statusCode">The HTTP status the failure maps to.</param>
    /// <param name="message">The sanitised, Admin-facing message.</param>
    /// <param name="errorCode">
    /// The stable, machine-readable job error code, or <c>null</c> when the
    /// failure carries no classification.
    /// </param>
    /// <param name="isRetryable">
    /// Whether the failure is transient and the work may be retried, or
    /// <c>null</c> when the failure carries no classification.
    /// </param>
    public ApiException(
        int statusCode,
        string message,
        string? errorCode,
        bool? isRetryable)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
        IsRetryable = isRetryable;
    }

    /// <summary>The HTTP status the failure maps to.</summary>
    public int StatusCode { get; }

    /// <summary>
    /// The stable, machine-readable job error code, when the failure
    /// carries one.
    /// </summary>
    public string? ErrorCode { get; }

    /// <summary>
    /// Whether the failure is transient, when the failure carries a
    /// classification.
    /// </summary>
    public bool? IsRetryable { get; }
}
