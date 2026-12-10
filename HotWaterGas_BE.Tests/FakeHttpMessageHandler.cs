using System.Net;
using System.Text;

namespace HotWaterGas_BE.Tests;

/// <summary>
/// An in-memory <see cref="HttpMessageHandler"/> that stands in for the
/// Python AI service.
/// </summary>
/// <remarks>
/// <para>
/// No socket is ever opened. The handler records what was sent and
/// returns whatever the test asked for, so the full request/response
/// cycle is exercised without a network.
/// </para>
/// <para>
/// The handler deliberately ignores cancellation unless the test opts in,
/// so the service's own deadline logic can be verified against a
/// transport that does <b>not</b> honour cancellation — the hardest case.
/// </para>
/// </remarks>
public sealed class FakeHttpMessageHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;

    /// <summary>How many requests reached the handler.</summary>
    public int CallCount { get; private set; }

    /// <summary>The most recent request, including its headers and body.</summary>
    public HttpRequestMessage? LastRequest { get; private set; }

    /// <summary>The body of the most recent request, as a string.</summary>
    public string LastRequestBody { get; private set; } = string.Empty;

    /// <summary>The headers of the most recent request.</summary>
    public IReadOnlyList<string> LastRequestHeaderNames { get; private set; } = Array.Empty<string>();

    /// <summary>
    /// Creates a handler that always answers with the given status and body.
    /// </summary>
    public FakeHttpMessageHandler(HttpStatusCode status, string body)
        : this((_, _) => Task.FromResult(Respond(status, body))) { }

    /// <summary>
    /// Creates a handler with a custom responder.
    /// </summary>
    /// <param name="responder">
    /// Produces the response for each request. The cancellation token is
    /// passed so a test can choose to ignore it.
    /// </param>
    public FakeHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
    {
        _responder = responder;
    }

    /// <summary>
    /// Creates a handler that never completes, to exercise the timeout path.
    /// </summary>
    public static FakeHttpMessageHandler ThatNeverCompletes() =>
        new((_, _) => Task.FromException<HttpResponseMessage>(
            new InvalidOperationException(
                "The handler must never produce a response for this test.")));

    /// <summary>
    /// Creates a handler that throws, to exercise the connection-failure path.
    /// </summary>
    public static FakeHttpMessageHandler ThatThrows(Exception error) =>
        new((_, _) => Task.FromException<HttpResponseMessage>(error));

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        CallCount++;
        LastRequest = request;

        LastRequestBody = request.Content is null
            ? string.Empty
            : await request.Content.ReadAsStringAsync(cancellationToken);

        LastRequestHeaderNames = request.Headers
            .Select(h => h.Key)
            .ToList();

        return await _responder(request, cancellationToken);
    }

    /// <summary>Builds a JSON response.</summary>
    public static HttpResponseMessage Respond(HttpStatusCode status, string body) =>
        new(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };

    /// <summary>Builds an <see cref="HttpClient"/> that uses this handler.</summary>
    public HttpClient ToHttpClient(TimeSpan? timeout = null) => new(this, disposeHandler: false)
    {
        BaseAddress = new Uri("http://python.test/"),
        Timeout = timeout ?? TimeSpan.FromSeconds(5),
    };
}
