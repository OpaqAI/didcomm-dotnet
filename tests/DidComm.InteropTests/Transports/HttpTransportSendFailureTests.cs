using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using AwesomeAssertions;
using DidComm.Exceptions;
using DidComm.Facade;
using DidComm.Messages;
using DidComm.Transports;
using DidComm.Transports.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly.CircuitBreaker;
using Polly.Timeout;
using Xunit;
using static DidComm.InteropTests.Transports.Proxy.HttpTransportHarness;

namespace DidComm.InteropTests.Transports;

/// <summary>
/// What a caller of <see cref="HttpDidCommTransport"/> gets when a send fails without an HTTP answer
/// (#132, FR-TRN-08): one documented type, <see cref="TransportException"/>, with no
/// <see cref="TransportException.HttpStatusCode"/> and the original exception inside, whether the
/// circuit breaker is open, no answer came in time, the outbound guard refused the address, the
/// connection failed or the host's own handler threw. A disposed container is an
/// <see cref="ObjectDisposedException"/>, told by asking the container; and the caller's cancellation is
/// always an <see cref="OperationCanceledException"/>, told by the token.
/// </summary>
/// <remarks>
/// The transport is built the way a host builds it (<c>UseHttpTransport</c>). Most cases replace the
/// named client's primary handler with <see cref="Peer"/>, so there is no network; the guard's refusal
/// runs on the real handler.
/// </remarks>
public sealed class HttpTransportSendFailureTests
{
    // The path stands for a capability URL: neither it nor the host may reach a message or a log line.
    private const string Endpoint = "https://agents.example/inbox/capability-7f3a9c";
    private const string OriginalText = "original text about " + Endpoint;

    // ----- every failure without an answer is a TransportException -------------------------------

    [Theory]
    [InlineData(false)] // two earlier sends failed and opened it
    [InlineData(true)]  // the send's own retries open it
    public async Task An_open_circuit_breaker_is_a_TransportException(bool openedByThisSend)
    {
        var peer = new Peer((_, _) => Answer(HttpStatusCode.ServiceUnavailable));
        await using var sp = BuildWith(peer, o =>
        {
            o.CircuitBreakerFailureThreshold = 2;
            o.MaxRetryAttempts = openedByThisSend ? 3 : 0;
        });
        for (var i = 0; !openedByThisSend && i < 2; i++)
            (await FailureAsync(sp)).Should().BeOfType<TransportException>().Which.HttpStatusCode.Should().Be(503);

        var thrown = await FailureAsync(sp);

        ShouldWrap(thrown).Should().BeOfType<BrokenCircuitException>();
        peer.Posts.Should().Be(2, "the breaker opens at the second failure and lets no further request out");
    }

    // One breaker per endpoint address (#131), and one exception type for its refusal: a host that catches
    // TransportException for the failing address goes on, and can go on to another address of that host.
    [Theory]
    [InlineData("/inbox/failing")]
    [InlineData("/moved")] // a healthy address that redirects to the failing one
    public async Task The_open_breaker_of_one_address_is_a_TransportException_and_another_address_of_the_host_is_sent_to(string path)
    {
        const string host = "https://agents.example";
        var peer = new Peer((request, _) => request.RequestUri!.AbsolutePath switch
        {
            "/inbox/failing" => Answer(HttpStatusCode.ServiceUnavailable),
            "/moved" => Redirect(host + "/inbox/failing"),
            _ => Answer(HttpStatusCode.Accepted),
        });
        await using var sp = BuildWith(peer, o =>
        {
            o.CircuitBreakerFailureThreshold = 2;
            o.CircuitBreakerOpenDuration = TimeSpan.FromMinutes(30); // open for longer than the test takes
        });
        for (var i = 0; i < 2; i++)
            (await FailureAsync(sp, host + "/inbox/failing")).Should().BeOfType<TransportException>().Which.HttpStatusCode.Should().Be(503);

        var thrown = await FailureAsync(sp, host + path);
        var elsewhere = await sp.GetRequiredService<IDidCommTransport>().SendAsync(Request(host + "/inbox/healthy"), CancellationToken.None);

        ShouldWrap(thrown).Should().BeOfType<BrokenCircuitException>();
        elsewhere.Accepted.Should().BeTrue("the healthy address has a breaker of its own");
        peer.Posts.Should().Be(path == "/moved" ? 4 : 3, "no request reached the failing address after its breaker opened");
    }

    [Theory]
    [InlineData(nameof(HttpTransportOptions.RequestTimeout))]
    [InlineData(nameof(HttpClient.Timeout))]
    public async Task No_answer_in_time_is_a_TransportException(string limit)
    {
        var peer = new Peer(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        });
        var shortLimit = TimeSpan.FromMilliseconds(100);
        await using var sp = BuildWith(
            peer,
            o => o.RequestTimeout = limit == nameof(HttpTransportOptions.RequestTimeout) ? shortLimit : HangGuard,
            s => s.AddHttpClient(HttpDidCommTransport.HttpClientName)
                .ConfigureHttpClient(c => c.Timeout = limit == nameof(HttpClient.Timeout) ? shortLimit : HangGuard));

        var thrown = await FailureAsync(sp);

        var original = ShouldWrap(thrown);
        if (limit == nameof(HttpTransportOptions.RequestTimeout))
            original.Should().BeOfType<TimeoutRejectedException>();
        else
            original.Should().BeOfType<TaskCanceledException>().Which.InnerException.Should().BeOfType<TimeoutException>();
    }

    [Theory]
    [InlineData(nameof(IOException))]
    [InlineData(nameof(InvalidOperationException))]
    [InlineData(nameof(OperationCanceledException))] // of the handler's own making: the caller cancelled nothing
    [InlineData(nameof(IsolatedCircuitException))]   // from a breaker of the host's own
    [InlineData(nameof(HttpRequestException))]
    [InlineData(nameof(TransportException))]         // our own type: a handler may use this library too
    [InlineData(nameof(ObjectDisposedException))]    // of something under this one send: the container is alive
    public async Task Whatever_a_hosts_own_handler_throws_is_a_TransportException(string kind)
    {
        var fault = Fault(kind);
        await using var sp = BuildWith(new Peer((_, _) => throw fault));

        var thrown = await FailureAsync(sp);

        ShouldWrap(thrown).Should().BeSameAs(fault);
    }

    // A host's authentication handler may report its own token server's 401 this way. HttpStatusCode
    // is the recipient's answer, and direct push reads it as "the recipient refused this message".
    [Theory]
    [InlineData("on an HttpRequestException")]
    [InlineData("on a TransportException inside an HttpRequestException")]
    [InlineData("on a TransportException")]
    public async Task A_status_another_server_answered_is_never_reported_as_the_recipients(string where)
    {
        Exception fault = where switch
        {
            "on an HttpRequestException" => new HttpRequestException("token server said 401", inner: null, HttpStatusCode.Unauthorized),
            "on a TransportException" => new TransportException("token server said 401", 401, "https"),
            _ => new HttpRequestException("token server", new TransportException("token server said 401", 401, "https")),
        };
        await using var sp = BuildWith(new Peer((_, _) => throw fault));

        var thrown = await FailureAsync(sp);

        ShouldWrap(thrown).Should().BeSameAs(fault);
    }

    [Fact]
    public async Task A_failure_after_a_followed_307_names_the_scheme_of_the_hop_that_failed()
    {
        var peer = new Peer((request, _) => request.RequestUri!.Scheme == "http"
            ? Redirect(Endpoint)
            : throw Fault(nameof(IOException)));
        await using var sp = BuildWith(peer);

        var thrown = await FailureAsync(sp, "http://agents.example/inbox");

        ShouldWrap(thrown).Should().BeOfType<IOException>();
        peer.Posts.Should().Be(2);
    }

    // ----- a disposed container --------------------------------------------------------------------

    // What a disposed container really does to a send, not a handler that throws the exception. The
    // client factory hands out a handler it has built without asking the container again.
    [Fact]
    public async Task A_send_that_needs_the_disposed_container_is_an_ObjectDisposedException()
    {
        var peer = new Peer((_, _) => Answer(HttpStatusCode.Accepted));
        var sp = BuildWith(peer);
        var transport = sp.GetRequiredService<IDidCommTransport>();
        await sp.DisposeAsync();

        var thrown = await SendExpectingFailureAsync(transport, Endpoint);

        thrown.Should().BeOfType<ObjectDisposedException>("no handler was built, and none can be any more")
            .Which.InnerException.Should().BeOfType<ObjectDisposedException>("the original says what was asked for");
        peer.Posts.Should().Be(0);
    }

    [Fact]
    public async Task A_handler_that_is_already_built_serves_after_the_container_is_disposed_until_it_has_to_be_rebuilt()
    {
        var peer = new Peer((_, _) => Answer(HttpStatusCode.Accepted));
        var sp = BuildWith(peer, more: s => s.AddHttpClient(HttpDidCommTransport.HttpClientName).SetHandlerLifetime(TimeSpan.FromSeconds(1)));
        var transport = sp.GetRequiredService<IDidCommTransport>();
        await SendAsync(transport, Endpoint);
        await sp.DisposeAsync();

        // Sends go out until the factory drops the handler; the one that meets that says why it fails.
        Exception? thrown = null;
        using var hangGuard = new CancellationTokenSource(HangGuard);
        while (thrown is null)
        {
            await Task.Delay(50, hangGuard.Token);
            thrown = await Record.ExceptionAsync(() => SendAsync(transport, Endpoint));
        }

        thrown.Should().BeOfType<ObjectDisposedException>(Describe(thrown));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_handler_that_asks_the_container_on_every_send_is_told_apart_by_the_containers_state(bool containerDisposed)
    {
        // A scope of the handler's own is disposed, or the container itself.
        IServiceProvider? asked = null;
        var sp = BuildWith(new Peer((_, _) =>
        {
            asked!.GetService<ILoggerFactory>();
            return Answer(HttpStatusCode.Accepted);
        }));
        var scope = sp.CreateScope();
        asked = containerDisposed ? sp : scope.ServiceProvider;
        var transport = sp.GetRequiredService<IDidCommTransport>();
        await SendAsync(transport, Endpoint);
        scope.Dispose();
        if (containerDisposed)
            await sp.DisposeAsync();

        var thrown = await SendExpectingFailureAsync(transport, Endpoint);

        if (containerDisposed)
            thrown.Should().BeOfType<ObjectDisposedException>(Describe(thrown));
        else
            ShouldWrap(thrown).Should().BeOfType<ObjectDisposedException>();
        await sp.DisposeAsync();
    }

    [Fact]
    public async Task A_transport_built_by_hand_knows_no_container_so_a_disposed_object_is_a_failed_send()
    {
        var fault = Fault(nameof(ObjectDisposedException));
        var transport = new HttpDidCommTransport(new FaultyFactory(fault), Options.Create(new HttpTransportOptions { MaxRetryAttempts = 0 }));

        var thrown = await SendExpectingFailureAsync(transport, Endpoint);

        ShouldWrap(thrown).Should().BeSameAs(fault);
    }

    // ----- the outbound guard's refusal ----------------------------------------------------------

    // The real handler and the default policy, which refuses loopback: at the endpoint, and at the
    // address a 307 leads to. The refusal is inside, like whatever else ends a send without an answer.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_guards_refusal_at_connect_time_is_inside_the_failed_send(bool afterARedirect)
    {
        var refused = $"http://127.0.0.1:{ClosedLoopbackPort()}/inbox";
        var logs = new HttpTransportResponseTests.ListLogger();
        await using var sp = Build(more: s =>
        {
            s.AddSingleton<ILogger<HttpDidCommTransport>>(logs);
            s.AddHttpClient(HttpDidCommTransport.HttpClientName).AddHttpMessageHandler(() => new Before((request, _) =>
                request.RequestUri!.Scheme == "https" ? Redirect(refused) : null));
        });

        var thrown = await FailureAsync(sp, afterARedirect ? Endpoint : refused);

        var refusal = RefusalInside(thrown, "http");
        refusal.Message.Should().StartWith("Refusing to connect to '127.0.0.1:").And.Contain("private or reserved");
        refusal.StackTrace.Should().Contain(nameof(OutboundEndpointGuard), "the trace still says where the refusal was made");
        logs.Entries.Should().ContainSingle()
            .Which.Should().Be((LogLevel.Debug, "HttpDidCommTransport POST over http failed: HttpRequestException"));
    }

    // The host's handler asks its token service through the same client first, and the guard refuses
    // that address. The refusal is genuine, and it is not about this POST, which never went out.
    [Fact]
    public async Task A_refusal_of_a_request_the_handler_makes_first_is_not_reported_as_the_sends_own()
    {
        var token = $"https://127.0.0.1:{ClosedLoopbackPort()}/token";
        var posts = 0;
        await using var sp = Build(more: s => s.AddHttpClient(HttpDidCommTransport.HttpClientName).AddHttpMessageHandler(() => new Before(async (_, next) =>
        {
            await next(new HttpRequestMessage(HttpMethod.Get, token));
            posts++;
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        })));

        var thrown = await FailureAsync(sp);

        RefusalInside(thrown, "https").Message.Should().StartWith("Refusing to connect to '127.0.0.1:");
        thrown.Message.Should().StartWith("The HTTP send failed (").And.NotContain("127.0.0.1");
        posts.Should().Be(0, "precondition: the token request failed");
    }

    // The client factory keeps the exception of a handler factory that failed and throws the same one
    // again until the handler's lifetime ends. Throwing an object again adds to its stack trace, so
    // nothing of what is inside may be thrown by the transport itself.
    [Fact]
    public async Task One_failure_of_the_handler_factory_serves_many_sends_without_growing()
    {
        var builds = 0;
        var settings = $"https://127.0.0.1:{ClosedLoopbackPort()}/settings";
        await using var sp = Build(more: s => s.AddHttpClient(HttpDidCommTransport.HttpClientName).ConfigurePrimaryHttpMessageHandler(() =>
        {
            builds++;
            var guard = new OutboundEndpointGuard(new OutboundEndpointPolicy());
            using var client = new HttpClient(new SocketsHttpHandler
            {
                UseProxy = false, // or the callback gets the address of the process's proxy, if one is set
                ConnectCallback = async (context, ct) => new NetworkStream(await guard.ConnectAsync(context.DnsEndPoint, ct), ownsSocket: true),
            });
            client.GetStringAsync(settings).GetAwaiter().GetResult();
            return new SocketsHttpHandler();
        }));

        await FailureAsync(sp); // the send that ran the factory has the factory's own frames in its trace
        var second = await FailureAsync(sp);
        var refusal = RefusalInside(second, "https");
        var lengths = Chain(second).Skip(1).Select(e => e.StackTrace!.Length).ToList();
        Exception last = second;
        for (var i = 0; i < 100; i++)
            last = await FailureAsync(sp);

        builds.Should().Be(1, "precondition: one failed build serves every send");
        RefusalInside(last, "https").Should().BeSameAs(refusal, "precondition: the factory hands out the same object");
        last.Should().NotBeSameAs(second, "the transport's own exception is a new one for every send");
        Chain(last).Skip(1).Select(e => e.StackTrace!.Length).Should().Equal(lengths);
    }

    /// <summary>The guard's refusal inside the failed send: <see cref="TransportException"/>, <see cref="HttpRequestException"/>, the refusal.</summary>
    private static TransportException RefusalInside(Exception thrown, string scheme)
    {
        var failure = thrown.Should().BeOfType<TransportException>(Describe(thrown)).Which;
        failure.HttpStatusCode.Should().BeNull("the endpoint did not answer");
        failure.Scheme.Should().Be(scheme, "that is the hop that failed");
        return failure.InnerException.Should().BeOfType<HttpRequestException>()
            .Which.InnerException.Should().BeOfType<TransportException>().Which;
    }

    // A host's handler may use this library for a side trip of its own (a token service, a relay) and
    // report what that threw, in the shape a refusal of the guard has.
    [Fact]
    public async Task A_TransportException_of_a_handlers_own_is_inside_the_failed_send()
    {
        var fault = new HttpRequestException("handler failure", new TransportException("prior wss://other.example/private", httpStatusCode: null, scheme: "wss"));
        await using var sp = BuildWith(new Peer((_, _) => throw fault));

        var thrown = await FailureAsync(sp);

        ShouldWrap(thrown).Should().BeSameAs(fault);
        thrown.Message.Should().Be("The HTTP send failed (Unknown). The inner exception says why.");
    }

    // This is the exact shape Polly builds: a breaker that opened because the guard refused a host puts
    // that failure inside its own exception. Whoever sends next, to any host behind the same breaker,
    // gets it, so the refusal in there may be about a host this caller never sent to. The handler
    // throws the shape itself, so the test holds whether breakers are shared or per destination, and
    // whether or not a refusal counts as a failure.
    [Fact]
    public async Task An_open_breaker_never_hands_out_the_refusal_of_another_host_it_carries()
    {
        var broken = new BrokenCircuitException(
            "The circuit is now open and is not allowing calls.",
            new HttpRequestException(
                "Refusing to connect to 'other.internal:80'",
                new TransportException("Refusing to connect to 'other.internal:80': every resolved address is private or reserved (SSRF defense).")));
        await using var sp = BuildWith(new Peer((_, _) => throw broken));

        var thrown = await FailureAsync(sp);

        ShouldWrap(thrown).Should().BeSameAs(broken);
        thrown.Message.Should().Contain("circuit breaker is open").And.NotContain("other.internal");
    }

    // ----- the caller's own cancellation ---------------------------------------------------------

    [Theory]
    [InlineData(null)] // the handler lets the cancellation through
    [InlineData(nameof(IOException))]
    [InlineData(nameof(BrokenCircuitException))]
    [InlineData(nameof(TransportException))]
    [InlineData(nameof(ObjectDisposedException))]
    public async Task A_send_its_caller_cancels_is_a_cancellation_whatever_the_handler_reports(string? reportedAs)
    {
        var fault = reportedAs is null ? null : Fault(reportedAs);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var peer = new Peer(async (_, ct) =>
        {
            sent.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException) when (fault is not null)
            {
                throw fault;
            }
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        });
        var logs = new HttpTransportResponseTests.ListLogger();
        await using var sp = BuildWith(peer, logger: logs);
        using var caller = new CancellationTokenSource();

        var sending = sp.GetRequiredService<IDidCommTransport>().SendAsync(Request(Endpoint), caller.Token);
        await sent.Task.WaitAsync(HangGuard);
        await caller.CancelAsync();
        var thrown = await Record.ExceptionAsync(() => sending.WaitAsync(HangGuard));

        var cancelled = thrown.Should().BeAssignableTo<OperationCanceledException>(Describe(thrown!)).Which;
        if (fault is not null)
        {
            cancelled.InnerException.Should().BeSameAs(fault);
            cancelled.CancellationToken.Should().Be(caller.Token);
        }
        logs.Entries.Should().BeEmpty("a cancelled send is not a failed one");
    }

    // ----- the text --------------------------------------------------------------------------------

    [Theory]
    [InlineData(nameof(BrokenCircuitException), "The HTTP send failed: the circuit breaker is open after repeated failures. Try again later.")]
    [InlineData(nameof(TimeoutRejectedException), "The HTTP send failed: no answer arrived in time.")]
    [InlineData(nameof(OperationCanceledException), "The HTTP send failed: no answer arrived in time.")]
    [InlineData(nameof(HttpRequestException), "The HTTP send failed (ConnectionError). The inner exception says why.")]
    [InlineData(nameof(IOException), "The HTTP send failed. The inner exception says why.")]
    public async Task The_message_is_fixed_text_that_names_no_endpoint_and_repeats_nothing_of_the_original(string kind, string expected)
    {
        await using var sp = BuildWith(new Peer((_, _) => throw Fault(kind)));

        var thrown = await FailureAsync(sp);

        ShouldWrap(thrown).Message.Should().Be(OriginalText, "precondition: the original does name the endpoint");
        thrown.Message.Should().Be(expected);
    }

    [Theory]
    [InlineData(nameof(BrokenCircuitException))]
    [InlineData(nameof(IOException))]
    public async Task One_Debug_line_names_the_scheme_and_the_type_of_the_original_exception(string kind)
    {
        var logs = new HttpTransportResponseTests.ListLogger();
        await using var sp = BuildWith(new Peer((_, _) => throw Fault(kind)), logger: logs);

        await FailureAsync(sp);

        logs.Entries.Should().ContainSingle()
            .Which.Should().Be((LogLevel.Debug, $"HttpDidCommTransport POST over https failed: {kind}"));
    }

    [Fact]
    public async Task A_logging_provider_that_throws_does_not_change_the_failure()
    {
        var fault = Fault(nameof(IOException));
        await using var sp = BuildWith(new Peer((_, _) => throw fault), logger: new ThrowingLogger());

        var thrown = await FailureAsync(sp);

        ShouldWrap(thrown).Should().BeSameAs(fault);
    }

    [Fact]
    public async Task A_send_that_HttpClient_Timeout_ended_is_logged_by_the_facade_as_a_failed_send()
    {
        var peer = new Peer(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        });
        using var logs = new CapturingLoggerProvider();
        await using var sp = BuildWith(peer, more: services =>
        {
            services.AddLogging(b => b.AddProvider(logs));
            services.AddHttpClient(HttpDidCommTransport.HttpClientName).ConfigureHttpClient(c => c.Timeout = TimeSpan.FromMilliseconds(100));
        });
        var client = sp.GetRequiredService<DidCommClient>();

        var thrown = await Record.ExceptionAsync(() => client
            .SendPackedAsync("{}"u8.ToArray(), new Uri($"https://{PublicHost}/inbox"), MediaTypes.Encrypted)
            .WaitAsync(HangGuard));

        thrown.Should().BeOfType<TransportException>();
        logs.Entries.Should().Contain("Send failed with TransportException.");
    }

    // ----- not a failed send, and a redirect that leads nowhere ------------------------------------

    [Fact]
    public async Task A_media_type_that_does_not_parse_is_the_callers_FormatException_and_nothing_is_sent()
    {
        var peer = new Peer((_, _) => Answer(HttpStatusCode.Accepted));
        await using var sp = BuildWith(peer);
        var request = new TransportRequest(new Uri(Endpoint), new byte[] { 0x7b, 0x7d }, "not a media type");

        var thrown = await Record.ExceptionAsync(() => sp.GetRequiredService<IDidCommTransport>().SendAsync(request, CancellationToken.None));

        thrown.Should().BeOfType<FormatException>();
        peer.Posts.Should().Be(0);
    }

    // The peer writes the Location. A relative reference can parse on its own and still give no URI
    // once it is resolved against the endpoint.
    [Theory]
    [InlineData("//[bad")]
    [InlineData("//host:99999/")]
    [InlineData("//exa%20mple/x")]
    [InlineData("///")]
    [InlineData("http://host:99999/")] // absolute: the header itself does not parse
    public async Task A_307_whose_Location_is_not_a_usable_URI_is_a_refused_redirect(string location)
    {
        var peer = new Peer((_, _) => Redirect(location));
        await using var sp = BuildWith(peer);

        var thrown = await FailureAsync(sp);

        var failure = thrown.Should().BeOfType<TransportException>(Describe(thrown)).Which;
        failure.HttpStatusCode.Should().Be(307);
        failure.Scheme.Should().Be("https");
        peer.Posts.Should().Be(1);
    }

    // ----- the harness -----------------------------------------------------------------------------

    /// <summary>The HTTP transport over <paramref name="peer"/>: no retries unless <paramref name="configure"/> says so.</summary>
    /// <param name="peer">Answers in place of the network.</param>
    /// <param name="configure">Transport options for the case.</param>
    /// <param name="more">Further registrations.</param>
    /// <param name="logger">The transport's logger, when the case reads it.</param>
    private static ServiceProvider BuildWith(
        Peer peer,
        Action<HttpTransportOptions>? configure = null,
        Action<IServiceCollection>? more = null,
        ILogger<HttpDidCommTransport>? logger = null) =>
        Build(configure, services =>
        {
            services.AddHttpClient(HttpDidCommTransport.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => peer);
            if (logger is not null)
                services.AddSingleton(logger);
            more?.Invoke(services);
        });

    /// <summary>What a send to <paramref name="endpoint"/> threw; the caller's token is never cancelled.</summary>
    private static Task<Exception> FailureAsync(IServiceProvider services, string endpoint = Endpoint) =>
        SendExpectingFailureAsync(services.GetRequiredService<IDidCommTransport>(), endpoint);

    /// <summary>
    /// The checks every wrapped failure passes: a <see cref="TransportException"/> with no HTTP status,
    /// the scheme of the hop that failed (https in every case here) and an exception inside.
    /// </summary>
    /// <returns>The exception inside.</returns>
    private static Exception ShouldWrap(Exception thrown)
    {
        var failure = thrown.Should().BeOfType<TransportException>(Describe(thrown)).Which;
        failure.HttpStatusCode.Should().BeNull("the endpoint did not answer");
        failure.Scheme.Should().Be("https");
        return failure.InnerException.Should().NotBeNull().And.Subject.Should().BeAssignableTo<Exception>().Which;
    }

    private static Exception Fault(string kind) => kind switch
    {
        nameof(IOException) => new IOException(OriginalText),
        nameof(InvalidOperationException) => new InvalidOperationException(OriginalText),
        nameof(OperationCanceledException) => new OperationCanceledException(OriginalText),
        nameof(BrokenCircuitException) => new BrokenCircuitException(OriginalText),
        nameof(IsolatedCircuitException) => new IsolatedCircuitException(OriginalText),
        nameof(TimeoutRejectedException) => new TimeoutRejectedException(OriginalText),
        nameof(HttpRequestException) => new HttpRequestException(HttpRequestError.ConnectionError, OriginalText),
        nameof(TransportException) => new TransportException(OriginalText),
        nameof(ObjectDisposedException) => new ObjectDisposedException("handler", OriginalText),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "No such fault."),
    };

    private static TransportRequest Request(string endpoint) =>
        new(new Uri(endpoint), new byte[] { 0x7b, 0x7d }, "application/didcomm-encrypted+json");

    private static Task<HttpResponseMessage> Answer(HttpStatusCode status) => Task.FromResult(new HttpResponseMessage(status));

    private static Task<HttpResponseMessage> Redirect(string location)
    {
        var response = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
        response.Headers.TryAddWithoutValidation("Location", location).Should().BeTrue();
        return Task.FromResult(response);
    }

    /// <summary>The named client's primary handler: answers by script and counts the requests that reach it.</summary>
    private sealed class Peer(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        private int _posts;

        public int Posts => Volatile.Read(ref _posts);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _posts);
            return respond(request, cancellationToken);
        }
    }

    /// <summary>A handler of the host in front of the real one: answers itself, or lets the request go on when it has no answer.</summary>
    private sealed class Before(Func<HttpRequestMessage, Func<HttpRequestMessage, Task<HttpResponseMessage>>, Task<HttpResponseMessage>?> answer) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => answer(request, r => base.SendAsync(r, cancellationToken)) ?? base.SendAsync(request, cancellationToken);
    }

    /// <summary>A client factory of a host that builds the transport without a container.</summary>
    private sealed class FaultyFactory(Exception fault) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw fault;
    }

    private sealed class ThrowingLogger : ILogger<HttpDidCommTransport>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => throw new InvalidOperationException("logging provider down");
    }
}
