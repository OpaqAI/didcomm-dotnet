using System.Net;
using System.Net.Http;
using System.Text;
using AwesomeAssertions;
using DidComm.Exceptions;
using DidComm.InteropTests.Transports.Proxy;
using DidComm.Messages;
using DidComm.Transports;
using DidComm.Transports.Http;
using Microsoft.Extensions.DependencyInjection;
using Polly.CircuitBreaker;
using Xunit;
using static DidComm.InteropTests.Transports.Proxy.HttpTransportHarness;

namespace DidComm.InteropTests.Transports;

/// <summary>
/// The adversarial pass on #132: what a hostile endpoint writes on a real socket, and the parts of a
/// failed send that a plausible change could break without any other test noticing.
/// </summary>
public sealed class HttpTransportSendFailureAdvTests
{
    // ----- a hostile endpoint on a real socket -----------------------------------------------------

    [Theory]
    [InlineData("")] // it reads the request and hangs up
    [InlineData("\0\0garbage\r\n\r\n")]
    [InlineData("HTTP/1.1 4030 Too-long-a-status\r\n\r\n")]
    [InlineData("HTTP/1.1 403 bare\rreturn\r\nContent-Length: 0\r\n\r\n")]
    [InlineData("HTTP/1.1 200 OK\r\nno colon in this header\r\n\r\n")]
    [InlineData("1xx flood")]
    public async Task An_endpoint_that_answers_with_no_usable_response_is_a_TransportException_without_a_status(string answer)
    {
        if (answer == "1xx flood")
            answer = string.Concat(Enumerable.Repeat("HTTP/1.1 100 Continue\r\n\r\n", 20_000));
        await using var peer = new StandInProxy(c => c.WriteAsync(answer));
        await using var sp = Build(o => o.OutboundEndpointPolicy = new OutboundEndpointPolicy { BlockPrivateNetworks = false });

        var thrown = await SendExpectingFailureAsync(sp.GetRequiredService<IDidCommTransport>(), $"http://127.0.0.1:{peer.Port}/capability-7f3a9c");

        var failure = thrown.Should().BeOfType<TransportException>(Describe(thrown)).Which;
        failure.HttpStatusCode.Should().BeNull("a status direct push could read as a refusal needs a whole, valid answer");
        failure.Message.Should().NotContain("127.0.0.1").And.NotContain("capability");
    }

    // A Location of file:// and one bidirectional control character: .NET 10's parser throws on it, and
    // the header is parsed when it is read, so the throw came out of the send (UntrustedUri).
    [Theory]
    [InlineData("307 Temporary Redirect", 307)]
    [InlineData("202 Accepted", null)] // not a redirect: nothing reads the header
    public async Task An_endpoint_whose_Location_makes_the_parser_throw_is_answered_like_one_with_an_unusable_Location(string status, int? refusedWith)
    {
        var posts = 0;
        await using var peer = new StandInProxy(c =>
        {
            Interlocked.Increment(ref posts);
            // In UTF-8, as .NET reads a Location: StandInProxy writes ASCII.
            return c.Stream.WriteAsync(Encoding.UTF8.GetBytes($"HTTP/1.1 {status}\r\nLocation: file://\u200F\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")).AsTask();
        });
        await using var sp = Build(o => o.OutboundEndpointPolicy = new OutboundEndpointPolicy { BlockPrivateNetworks = false });

        var thrown = await Record.ExceptionAsync(() => SendAsync(sp.GetRequiredService<IDidCommTransport>(), $"http://127.0.0.1:{peer.Port}/inbox"));

        if (refusedWith is null)
            thrown.Should().BeNull();
        else
            thrown.Should().BeOfType<TransportException>().Which.HttpStatusCode.Should().Be(refusedWith);
        posts.Should().Be(1);
    }

    // ----- a followed redirect ---------------------------------------------------------------------

    // Resolved against the first endpoint instead, the message would go to a host that never answered
    // this path, and the first host would get it twice.
    [Fact]
    public async Task A_relative_Location_is_resolved_against_the_hop_that_sent_it()
    {
        var posts = new List<string>();
        await using var sp = BuildOver(request =>
        {
            posts.Add(request.RequestUri!.ToString());
            return posts.Count switch
            {
                1 => Redirect("https://second.example/a/inbox"),
                2 => Redirect("moved"),
                _ => new HttpResponseMessage(HttpStatusCode.Accepted),
            };
        });

        await SendAsync(sp.GetRequiredService<IDidCommTransport>(), "https://first.example/inbox");

        posts.Should().Equal("https://first.example/inbox", "https://second.example/a/inbox", "https://second.example/a/moved");
    }

    // ----- a cancelled read of a returned body -----------------------------------------------------

    [Fact]
    public async Task A_cancelled_body_read_carries_the_callers_token_and_disposes_the_response()
    {
        using var caller = new CancellationTokenSource();
        var body = new CancellingContent(caller);
        await using var sp = BuildOver(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = body });
        var request = new TransportRequest(new Uri("https://agents.example/inbox"), new byte[] { 0x7b, 0x7d }, MediaTypes.Encrypted) { MaxResponseBytes = 1024 };

        var thrown = await Record.ExceptionAsync(() => sp.GetRequiredService<IDidCommTransport>().SendAsync(request, caller.Token));

        thrown.Should().BeAssignableTo<OperationCanceledException>(Describe(thrown!))
            .Which.CancellationToken.Should().Be(caller.Token);
        body.Disposed.Should().BeTrue("an undisposed response keeps its connection");
    }

    // ----- the outbound guard's refusal ------------------------------------------------------------

    // The refusal names a host and port, so a send may only get its own. A host's breaker or fallback
    // handler that reports as HttpRequestException carries its last failure, as Polly's exception does.
    [Fact]
    public async Task A_hosts_own_breaker_never_hands_out_the_refusal_of_another_host_it_carries()
    {
        var fault = new HttpRequestException(
            "the host's breaker is open",
            new BrokenCircuitException(
                "open",
                new HttpRequestException(
                    "Refusing to connect to 'other.internal:80'",
                    new TransportException("Refusing to connect to 'other.internal:80': every resolved address is private or reserved (SSRF defense)."))));
        await using var sp = BuildOver(_ => throw fault);

        var thrown = await SendExpectingFailureAsync(sp.GetRequiredService<IDidCommTransport>(), "https://agents.example/inbox");

        thrown.Should().BeOfType<TransportException>().Which.InnerException.Should().BeSameAs(fault);
        thrown.Message.Should().NotContain("other.internal");
    }

    // ----- the wrap stays outside the pipeline -----------------------------------------------------

    // The pipeline retries HttpRequestException by type: a wrap applied inside it would end retries
    // for every connection that fails.
    [Fact]
    public async Task A_connection_that_fails_is_still_retried_before_it_is_wrapped()
    {
        var posts = 0;
        await using var sp = BuildOver(
            _ => ++posts < 3 ? throw new HttpRequestException(HttpRequestError.ConnectionError, "refused") : new HttpResponseMessage(HttpStatusCode.Accepted),
            o => o.MaxRetryAttempts = 2);

        var result = await SendAsync(sp.GetRequiredService<IDidCommTransport>(), "https://agents.example/inbox");

        result.Accepted.Should().BeTrue();
        posts.Should().Be(3);
    }

    // ----- the harness -----------------------------------------------------------------------------

    private static ServiceProvider BuildOver(Func<HttpRequestMessage, HttpResponseMessage> respond, Action<HttpTransportOptions>? configure = null) =>
        Build(configure, s => s.AddHttpClient(HttpDidCommTransport.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new Stub(respond)));

    private static HttpResponseMessage Redirect(string location)
    {
        var response = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
        response.Headers.TryAddWithoutValidation("Location", location).Should().BeTrue();
        return response;
    }

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }

    /// <summary>A DIDComm body of unknown length: opening it cancels the caller and fails with a type of its own.</summary>
    private sealed class CancellingContent : HttpContent
    {
        private readonly CancellationTokenSource _caller;

        public CancellingContent(CancellationTokenSource caller)
        {
            _caller = caller;
            Headers.TryAddWithoutValidation("Content-Type", MediaTypes.Encrypted);
        }

        public bool Disposed { get; private set; }

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
        {
            _caller.Cancel();
            throw new IOException("aborted");
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => throw new NotSupportedException();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
