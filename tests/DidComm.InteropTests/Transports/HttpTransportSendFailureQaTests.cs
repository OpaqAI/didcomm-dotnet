using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using AwesomeAssertions;
using DidComm.Exceptions;
using DidComm.InteropTests.AspNetCore;
using DidComm.Messages;
using DidComm.Transports;
using DidComm.Transports.Http;
using DidComm.Transports.ReturnRoute;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Polly.CircuitBreaker;
using Xunit;
using static DidComm.InteropTests.Transports.Proxy.HttpTransportHarness;

namespace DidComm.InteropTests.Transports;

/// <summary>
/// The parts of a send outside the resilience pipeline (#132): the client factory, the destination
/// check through a <c>TrustedProxy</c>, and the read of a returned body. The caller's token decides a
/// cancellation there too, and a failing factory is a failed send, a <see cref="TransportException"/>.
/// Also what a receiving host logs when its own handler's send failed.
/// </summary>
public sealed class HttpTransportSendFailureQaTests
{
    private const string Endpoint = "http://203.0.113.10/inbox";

    // ----- the caller cancels while a returned body is read ----------------------------------------

    [Theory]
    [InlineData(nameof(IOException))]
    [InlineData(nameof(ObjectDisposedException))]
    [InlineData(nameof(InvalidOperationException))]
    public async Task A_cancelled_body_read_is_a_cancellation_whatever_the_stream_reports(string reportedAs)
    {
        using var caller = new CancellationTokenSource();
        var logs = new HttpTransportResponseTests.ListLogger();
        await using var sp = BuildOver(_ => ReturnedBody(caller, reportedAs), logs);

        var thrown = await Record.ExceptionAsync(() => sp.GetRequiredService<IDidCommTransport>().SendAsync(Request(maxResponseBytes: 1024), caller.Token));

        caller.IsCancellationRequested.Should().BeTrue("precondition: the body was read");
        thrown.Should().BeAssignableTo<OperationCanceledException>("the caller gave up on the send");
        logs.Warnings.Should().BeEmpty("a cancelled send is not a discarded response");
    }

    [Fact]
    public async Task A_return_route_send_cancelled_during_the_body_read_is_a_cancellation_at_the_facade()
    {
        using var caller = new CancellationTokenSource();
        await using var host = await ReturnRouteTestHost.StartAsync();
        Func<HttpMessageHandler> stub = () => new Stub(_ => ReturnedBody(caller, nameof(IOException)));
        await using var client = ReturnRouteClientHarness.Create(host, stub);

        var thrown = await Record.ExceptionAsync(() => client.Client.SendAsync(
            host.RecordingMessage(host.Alice).Build(), client.ToServer() with { ReturnRoute = ReturnRouteMode.All }, caller.Token));

        caller.IsCancellationRequested.Should().BeTrue("precondition: the body was read");
        thrown.Should().BeAssignableTo<OperationCanceledException>(Describe(thrown!));
    }

    // ----- the destination check through a TrustedProxy --------------------------------------------

    [Theory]
    [InlineData(false)] // the token is cancelled before the call
    [InlineData(true)]  // it is cancelled as a 307 to a guarded address arrives
    public async Task A_cancelled_send_through_a_proxy_is_a_cancellation_not_the_guards_refusal(bool redirected)
    {
        using var caller = new CancellationTokenSource();
        await using var sp = Build(
            o => o.TrustedProxy = new WebProxy("http://127.0.0.1:9"),
            s => s.AddHttpClient(HttpDidCommTransport.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new Stub(_ =>
            {
                caller.Cancel();
                var answer = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
                answer.Headers.Location = new Uri("http://127.0.0.1/inbox");
                return answer;
            })));
        if (!redirected)
            await caller.CancelAsync();

        var thrown = await Record.ExceptionAsync(() => sp.GetRequiredService<IDidCommTransport>()
            .SendAsync(Request(endpoint: redirected ? Endpoint : "http://127.0.0.1/inbox"), caller.Token));

        thrown.Should().BeAssignableTo<OperationCanceledException>(Describe(thrown!));
    }

    // ----- the client factory ----------------------------------------------------------------------

    [Fact]
    public async Task A_handler_factory_that_fails_when_the_handler_is_rebuilt_is_a_failed_send()
    {
        // IHttpClientFactory rebuilds the named client's handler every HandlerLifetime (2 minutes by
        // default), so host code that reads a certificate there runs again long after start-up.
        var builds = 0;
        await using var sp = Build(more: s => s.AddHttpClient(HttpDidCommTransport.HttpClientName)
            .SetHandlerLifetime(TimeSpan.FromSeconds(1))
            .ConfigurePrimaryHttpMessageHandler(() => Interlocked.Increment(ref builds) == 1
                ? new Stub(_ => new HttpResponseMessage(HttpStatusCode.Accepted))
                : throw new IOException("the client certificate cannot be read")));
        var transport = sp.GetRequiredService<IDidCommTransport>();
        (await transport.SendAsync(Request(), CancellationToken.None)).Accepted.Should().BeTrue();

        // Every send succeeds until the factory rebuilds the handler; the one that meets it fails.
        Exception? thrown = null;
        using var hangGuard = new CancellationTokenSource(HangGuard);
        while (thrown is null)
        {
            await Task.Delay(50, hangGuard.Token);
            thrown = await Record.ExceptionAsync(() => transport.SendAsync(Request(), CancellationToken.None));
        }

        thrown.Should().BeOfType<TransportException>(Describe(thrown)).Which.InnerException.Should().BeOfType<IOException>();
    }

    // ----- what a host reads in its log ------------------------------------------------------------

    [Fact]
    public async Task A_failed_send_of_the_receivers_own_handler_is_not_logged_as_the_peers_bad_envelope()
    {
        await using var host = await ReturnRouteTestHost.StartAsync();
        host.Recorder.Behavior = (_, _) => throw new TransportException("The HTTP send failed.", new HttpRequestException("refused", new SocketException()));

        var response = await host.PostAsync(await host.AuthcryptAsync(host.Alice, host.RecordingMessage(host.Alice).Build()));

        response.Status.Should().Be(HttpStatusCode.BadRequest, "the peer learns nothing more than before");
        host.Logs.Records.Where(r => r.Text.StartsWith("DidComm receive:", StringComparison.Ordinal))
            .Should().ContainSingle().Which.Should().Be((LogLevel.Error, "DidComm receive: inbound processing failed (TransportException, innermost: SocketException)."));
    }

    // ----- pins: a cancelled send in states the tests of the change do not reach -------------------

    [Fact]
    public async Task A_cancelled_send_is_a_cancellation_while_the_breaker_is_open()
    {
        var logs = new HttpTransportResponseTests.ListLogger();
        await using var sp = BuildOver(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable), logs, o => o.CircuitBreakerFailureThreshold = 2);
        var transport = sp.GetRequiredService<IDidCommTransport>();
        for (var i = 0; i < 2; i++)
            await SendExpectingFailureAsync(transport, Endpoint);
        (await SendExpectingFailureAsync(transport, Endpoint)).InnerException.Should().BeOfType<BrokenCircuitException>("precondition: the breaker is open");
        logs.Entries.Clear();

        var thrown = await Record.ExceptionAsync(() => transport.SendAsync(Request(), new CancellationToken(canceled: true)));

        thrown.Should().BeAssignableTo<OperationCanceledException>();
        logs.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task A_send_cancelled_during_the_retry_back_off_is_a_cancellation()
    {
        var logs = new HttpTransportResponseTests.ListLogger();
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var sp = BuildOver(_ =>
        {
            answered.TrySetResult();
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        }, logs, o =>
        {
            o.MaxRetryAttempts = 3;
            o.RetryBaseDelay = TimeSpan.FromMinutes(5);
        });
        using var caller = new CancellationTokenSource();

        var sending = sp.GetRequiredService<IDidCommTransport>().SendAsync(Request(), caller.Token);
        await answered.Task.WaitAsync(HangGuard);
        await caller.CancelAsync();
        var thrown = await Record.ExceptionAsync(() => sending.WaitAsync(HangGuard));

        thrown.Should().BeAssignableTo<OperationCanceledException>();
        logs.Entries.Should().BeEmpty();
    }

    // ----- the harness -----------------------------------------------------------------------------

    private static ServiceProvider BuildOver(
        Func<HttpRequestMessage, HttpResponseMessage> respond,
        HttpTransportResponseTests.ListLogger logs,
        Action<HttpTransportOptions>? configure = null) =>
        Build(configure, s =>
        {
            s.AddHttpClient(HttpDidCommTransport.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new Stub(respond));
            s.AddSingleton<ILogger<HttpDidCommTransport>>(logs);
        });

    private static TransportRequest Request(int? maxResponseBytes = null, string endpoint = Endpoint) =>
        new(new Uri(endpoint), new byte[] { 0x7b, 0x7d }, MediaTypes.Encrypted) { MaxResponseBytes = maxResponseBytes };

    /// <summary>A 200 with a DIDComm body whose read cancels <paramref name="caller"/> and then fails with a type of its own.</summary>
    private static HttpResponseMessage ReturnedBody(CancellationTokenSource caller, string reportedAs)
    {
        var content = new StreamContent(new CancelledRead(caller, reportedAs switch
        {
            nameof(IOException) => new IOException("aborted"),
            nameof(ObjectDisposedException) => new ObjectDisposedException("stream"),
            _ => new InvalidOperationException("the decoder stopped"),
        }));
        content.Headers.TryAddWithoutValidation("Content-Type", MediaTypes.Encrypted).Should().BeTrue();
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }

    private sealed class CancelledRead(CancellationTokenSource caller, Exception failure) : MemoryStream
    {
        // Not seekable: the content then has no length, so the transport does read it.
        public override bool CanSeek => false;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            caller.Cancel();
            return ValueTask.FromException<int>(failure);
        }
    }
}
