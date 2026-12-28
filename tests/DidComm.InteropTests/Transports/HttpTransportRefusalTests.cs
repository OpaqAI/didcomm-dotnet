using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AwesomeAssertions;
using DidComm.Exceptions;
using DidComm.InteropTests.Transports.Proxy;
using DidComm.Transports;
using DidComm.Transports.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static DidComm.InteropTests.Transports.Proxy.HttpTransportHarness;

namespace DidComm.InteropTests.Transports;

/// <summary>
/// #129 (FR-TRN-08, FR-TRN-13): a destination that is refused is tried once and is not counted by the
/// circuit breaker, whether the <c>TrustedProxy</c> refuses the tunnel or the outbound endpoint check
/// refuses the address when the connection opens. A failure another attempt can cure is still retried
/// and counted.
/// </summary>
/// <remarks>
/// <para>
/// The settings make the two cases easy to tell apart: three retries and a breaker threshold of four,
/// so one send that fails for a transient reason makes four attempts and opens the breaker, and the
/// next send to the same destination makes none. A send the breaker blocks always goes to the
/// destination that failed, so the tests don't depend on how many destinations share a breaker.
/// </para>
/// <para>
/// A proxy that hangs up is retried and counted too, so the attempts alone don't show that it answered.
/// Where a test is about such an answer, it also looks at what the stand-in wrote and, where the
/// attempts can't tell, at the answer the client reports.
/// </para>
/// <para>
/// Nothing leaves the machine: public destinations are TEST-NET-3 literals that only the stand-in
/// answers for, and a name that does not resolve or a peer that never answers is played by
/// a stub handler.
/// </para>
/// </remarks>
public sealed class HttpTransportRefusalTests
{
    /// <summary>The first attempt and the three retries, which is also the breaker's threshold.</summary>
    private const int AllAttempts = 4;

    /// <summary>A second TEST-NET-3 address: the destination the proxy refuses.</summary>
    private const string RefusedHost = "203.0.113.20";

    /// <summary>A host of 312 characters, each label within the 63-character limit: a valid URI host that no lookup takes.</summary>
    private static readonly string LongHost = string.Join('.', Enumerable.Repeat(new string('a', 60), 5)) + ".example";

    private static ServiceProvider Transport(AttemptCounter attempts, Action<HttpTransportOptions> configure, Action<IServiceCollection>? more = null) =>
        Build(
            o =>
            {
                o.MaxRetryAttempts = AllAttempts - 1;
                o.CircuitBreakerFailureThreshold = AllAttempts;
                o.CircuitBreakerOpenDuration = TimeSpan.FromMinutes(5);
                configure(o);
            },
            services =>
            {
                CountAttempts(services, attempts);
                more?.Invoke(services);
            });

    /// <summary>Send to <paramref name="endpoint"/>, expect a failure, and return how many attempts it made.</summary>
    private static async Task<int> AttemptsOfAFailedSendAsync(IDidCommTransport transport, string endpoint, AttemptCounter attempts)
    {
        var before = attempts.Count;
        await SendExpectingFailureAsync(transport, endpoint);
        return attempts.Count - before;
    }

    /// <summary>
    /// More refused sends than the breaker's threshold, each making exactly one attempt: a refusal that
    /// was retried shows as more than one, and one that was counted ends in a send that makes none.
    /// </summary>
    private static async Task AssertTriedOnceAndNotCountedAsync(IDidCommTransport transport, string endpoint, AttemptCounter attempts)
    {
        for (var i = 1; i <= AllAttempts + 1; i++)
            (await AttemptsOfAFailedSendAsync(transport, endpoint, attempts)).Should().Be(1, "refused send {0} is tried once, and the refusals before it did not open the breaker", i);
    }

    /// <summary>
    /// One send that makes every attempt, then one to the same destination that the open breaker blocks.
    /// Returns what the first send threw, which is how its last attempt ended.
    /// </summary>
    private static async Task<Exception> AssertRetriedAndCountedAsync(IDidCommTransport transport, string endpoint, AttemptCounter attempts)
    {
        var error = await SendExpectingFailureAsync(transport, endpoint);
        attempts.Count.Should().Be(AllAttempts, "the first attempt and every retry");
        (await AttemptsOfAFailedSendAsync(transport, endpoint, attempts)).Should().Be(0, "each attempt was counted, so the breaker is open for this destination");
        return error;
    }

    /// <summary>The stand-in wrote these answers, in any order, and got no request besides them.</summary>
    private static async Task AssertAnsweredAsync(StandInProxy proxy, params string[] statuses)
    {
        var answers = await proxy.WaitForAnswersAsync(statuses.Length, HangGuard);
        answers.Select(a => a.Status).Should().BeEquivalentTo(statuses);
        proxy.Requests.Should().HaveCount(statuses.Length, "every request got an answer");
    }

    private static string[] Times(int count, string status) => Enumerable.Repeat(status, count).ToArray();

    /// <summary>
    /// Answer a <c>CONNECT</c> with <paramref name="tunnel"/> and a <c>POST</c> with
    /// <paramref name="post"/>, then close. The POST's one-byte body is read first: closing with unread
    /// data resets the connection, and the reset can reach the client before it has read the answer.
    /// </summary>
    private static Func<StandInConnection, Task> Answer(string tunnel, string post = "202 Accepted") => async c =>
    {
        if (c.RequestLine.StartsWith("CONNECT ", StringComparison.Ordinal))
        {
            await c.StatusAsync(tunnel, "Connection: close");
            return;
        }
        await c.Stream.ReadExactlyAsync(new byte[1], c.Stopping);
        await c.StatusAsync(post, "Connection: close");
    };

    // ----- the proxy's refusal ------------------------------------------------------------------

    [Theory]
    [InlineData("http", "403 Forbidden")]
    [InlineData("http", "407 Proxy Authentication Required")]
    [InlineData("https", "403 Forbidden")]
    public async Task A_tunnel_the_proxy_refuses_is_tried_once_and_not_counted(string proxyScheme, string status)
    {
        using var certificate = proxyScheme == "https" ? LoopbackCertificate() : null;
        await using var proxy = new StandInProxy(Answer(status), certificate: certificate);
        var attempts = new AttemptCounter();
        await using var sp = Transport(
            attempts,
            o => o.TrustedProxy = new WebProxy(proxy.Address(proxyScheme)),
            // Only so the client accepts the stand-in's own certificate for the connection to the proxy.
            services => services.AddHttpClient(HttpDidCommTransport.HttpClientName)
                .UseSocketsHttpHandler((h, _) => h.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true));
        var transport = sp.GetRequiredService<IDidCommTransport>();

        await AssertTriedOnceAndNotCountedAsync(transport, $"https://{RefusedHost}/inbox", attempts);
        // The stand-in records a request before it answers it, so each failed send's CONNECT is there.
        proxy.Requests.Should().Equal(Enumerable.Repeat($"CONNECT {RefusedHost}:443 HTTP/1.1", AllAttempts + 1), "one CONNECT for each send");

        (await SendAsync(transport, $"http://{PublicHost}/inbox")).Accepted.Should().BeTrue("the refusals must not block another destination");
    }

    [Theory]
    [InlineData("408 Request Timeout")]
    [InlineData("502 Bad Gateway")]
    [InlineData("503 Service Unavailable")]
    [InlineData("504 Gateway Timeout")]
    public async Task A_tunnel_the_proxy_could_not_open_is_retried_and_counted(string status)
    {
        await using var proxy = new StandInProxy(Answer(status));
        var attempts = new AttemptCounter();
        await using var sp = Transport(attempts, o => o.TrustedProxy = new WebProxy(proxy.Address()));

        await AssertRetriedAndCountedAsync(sp.GetRequiredService<IDidCommTransport>(), $"https://{RefusedHost}/inbox", attempts);
        await AssertAnsweredAsync(proxy, Times(AllAttempts, status));
    }

    [Theory]
    [InlineData(302, 1)]
    [InlineData(400, 1)]
    [InlineData(401, 1)]
    [InlineData(403, 1)]
    [InlineData(404, 1)]
    [InlineData(407, 1)]
    [InlineData(408, AllAttempts)]
    [InlineData(429, 1)]
    [InlineData(451, 1)]
    [InlineData(499, 1)]
    [InlineData(500, AllAttempts)]
    [InlineData(502, AllAttempts)]
    [InlineData(503, AllAttempts)]
    [InlineData(504, AllAttempts)]
    public async Task The_proxys_answer_to_a_CONNECT_is_judged_like_an_answer_to_the_request_itself(int status, int expected)
    {
        await using var proxy = new StandInProxy(Answer($"{status} Status", $"{status} Status"));
        var tunnelled = new AttemptCounter();
        var forwarded = new AttemptCounter();
        await using var https = Transport(tunnelled, o => o.TrustedProxy = new WebProxy(proxy.Address()));
        await using var http = Transport(forwarded, o => o.TrustedProxy = new WebProxy(proxy.Address()));

        var tunnelError = await SendExpectingFailureAsync(https.GetRequiredService<IDidCommTransport>(), $"https://{RefusedHost}/inbox");
        var forwardError = await SendExpectingFailureAsync(http.GetRequiredService<IDidCommTransport>(), $"http://{RefusedHost}/inbox");

        forwarded.Count.Should().Be(expected, "the answer to a forwarded request, which cannot be told from the destination's own");
        tunnelled.Count.Should().Be(expected, "the answer to the CONNECT");
        await AssertAnsweredAsync(proxy, Times(2 * expected, $"{status} Status"));
        Chain(tunnelError).OfType<HttpRequestException>().Select(e => (int?)e.StatusCode).Should().Equal(new int?[] { status }, "the client got it. Chain: {0}", Describe(tunnelError));
        Chain(forwardError).OfType<TransportException>().Select(e => e.HttpStatusCode).Should().Equal(new int?[] { status }, "the client got it. Chain: {0}", Describe(forwardError));
    }

    [Fact]
    public async Task Answering_the_proxys_challenge_is_part_of_the_one_attempt()
    {
        // With credentials to offer, the client answers a Basic challenge with a second CONNECT. The proxy
        // refuses that one too. Two CONNECTs, one attempt: an extra retry would make four.
        var offered = new ConcurrentQueue<bool>();
        await using var proxy = new StandInProxy(c =>
        {
            offered.Enqueue(c.OffersBasicCredentials);
            return c.StatusAsync("407 Proxy Authentication Required", "Proxy-Authenticate: Basic realm=\"stand-in\"", "Connection: close");
        });
        var attempts = new AttemptCounter();
        await using var sp = Transport(attempts, o => o.TrustedProxy = new WebProxy(proxy.Address())
        {
            Credentials = new NetworkCredential("user", "not-accepted"),
        });

        await AssertTriedOnceAndNotCountedAsync(sp.GetRequiredService<IDidCommTransport>(), $"https://{RefusedHost}/inbox", attempts);

        offered.Should().Equal(Enumerable.Repeat(new[] { false, true }, AllAttempts + 1).SelectMany(o => o), "each send asks, then offers the credentials once");
        await AssertAnsweredAsync(proxy, Times(2 * (AllAttempts + 1), "407 Proxy Authentication Required"));
    }

    [Fact]
    public async Task A_refusal_on_a_retry_ends_the_retries_there()
    {
        // The proxy can't open the tunnel twice, then says no: the refusal ends the send, whatever came before it.
        var answered = 0;
        await using var proxy = new StandInProxy(c => Answer(Interlocked.Increment(ref answered) <= 2 ? "503 Service Unavailable" : "403 Forbidden")(c));
        var attempts = new AttemptCounter();
        await using var sp = Transport(attempts, o => o.TrustedProxy = new WebProxy(proxy.Address()));

        var made = await AttemptsOfAFailedSendAsync(sp.GetRequiredService<IDidCommTransport>(), $"https://{RefusedHost}/inbox", attempts);

        made.Should().Be(3, "two failures that were retried, then the refusal, with one retry left over");
        await AssertAnsweredAsync(proxy, "503 Service Unavailable", "503 Service Unavailable", "403 Forbidden");
    }

    [Fact]
    public async Task A_socks_proxys_refusal_is_retried_and_counted_the_documented_limit()
    {
        // Reply 2 is "connection not allowed by ruleset" (RFC 1928 §6). .NET reports every SOCKS failure
        // the same way, with the reply code only in the message text, so it is treated as transient.
        await using var proxy = new StandInProxy { RespondToSocks = c => RefuseSocks5Async(c, reply: 2) };
        var attempts = new AttemptCounter();
        await using var sp = Transport(attempts, o => o.TrustedProxy = new WebProxy(proxy.Address("socks5")));

        var error = await AssertRetriedAndCountedAsync(sp.GetRequiredService<IDidCommTransport>(), $"http://{RefusedHost}/inbox", attempts);

        // The stand-in wrote the refusal each time, and the client got it: a hang-up or another reply is
        // retried and counted as well.
        var answers = await proxy.WaitForAnswersAsync(AllAttempts, HangGuard);
        answers.Select(a => a.SocksReply).Should().Equal(Enumerable.Repeat<byte?>(2, AllAttempts));
        proxy.Requests.Should().HaveCount(AllAttempts, "every request got an answer");
        Describe(error).Should().Contain("0x02", "the last attempt ended with the proxy's reply code");
    }

    // ----- the outbound endpoint check's refusal, when the connection opens -----------------------

    [Theory]
    [InlineData("http://10.0.0.1/inbox")]
    [InlineData("http://localhost/inbox")]
    public async Task An_address_refused_when_the_connection_opens_is_tried_once_and_not_counted(string endpoint)
    {
        await using var peer = new StandInProxy(Answer("unused"));
        var attempts = new AttemptCounter();
        await using var sp = Transport(attempts, o => o.OutboundEndpointPolicy = AllowingOnly("127.0.0.1"));
        var transport = sp.GetRequiredService<IDidCommTransport>();

        await AssertTriedOnceAndNotCountedAsync(transport, endpoint, attempts);

        (await SendAsync(transport, $"http://127.0.0.1:{peer.Port}/inbox")).Accepted.Should().BeTrue("the refusals must not block another destination");
    }

    [Fact]
    public async Task A_bypassed_destination_refused_when_the_connection_opens_is_tried_once_and_not_counted()
    {
        await using var proxy = new StandInProxy(Answer("unused"));
        var attempts = new AttemptCounter();
        await using var sp = Transport(attempts, o =>
        {
            o.TrustedProxy = new WebProxy(proxy.Address()) { BypassList = new[] { "localhost" } };
            // With the local lookup off, only the check made when the connection opens sees the address.
            o.OutboundEndpointPolicy = new OutboundEndpointPolicy { ResolveDnsNames = false };
        });
        var transport = sp.GetRequiredService<IDidCommTransport>();

        await AssertTriedOnceAndNotCountedAsync(transport, "http://localhost/inbox", attempts);
        proxy.Accepted.Should().Be(0, "a bypassed destination never goes to the proxy");

        (await SendAsync(transport, $"http://{PublicHost}/inbox")).Accepted.Should().BeTrue("the refusals must not block another destination");
    }

    [Fact]
    public async Task A_307_to_a_refused_address_is_followed_once()
    {
        await using var peer = new StandInProxy(async c =>
        {
            await c.Stream.ReadExactlyAsync(new byte[1], c.Stopping);
            await c.StatusAsync("307 Temporary Redirect", "Location: http://10.0.0.1/x", "Connection: close");
        });
        var attempts = new AttemptCounter();
        await using var sp = Transport(attempts, o => o.OutboundEndpointPolicy = AllowingOnly("127.0.0.1"));

        var made = await AttemptsOfAFailedSendAsync(sp.GetRequiredService<IDidCommTransport>(), $"http://127.0.0.1:{peer.Port}/inbox", attempts);

        made.Should().Be(2, "the request that was redirected, then one attempt at the refused address");
    }

    [Fact]
    public async Task A_host_name_no_lookup_takes_is_tried_once_and_not_counted()
    {
        await using var peer = new StandInProxy(Answer("unused"));
        var attempts = new AttemptCounter();
        await using var sp = Transport(attempts, o => o.OutboundEndpointPolicy = AllowingOnly("127.0.0.1"));
        var transport = sp.GetRequiredService<IDidCommTransport>();

        await AssertTriedOnceAndNotCountedAsync(transport, $"http://{LongHost}/inbox", attempts);

        (await SendAsync(transport, $"http://127.0.0.1:{peer.Port}/inbox")).Accepted.Should().BeTrue("the refusals must not block another destination");
    }

    // ----- a host's own connect callback ----------------------------------------------------------

    [Fact]
    public async Task A_transport_failure_of_the_hosts_own_callback_is_retried()
    {
        // A host may throw our public exception for a fault that passes. Only a refusal is final.
        await using var relay = new StandInProxy(Answer("unused"));
        var dials = 0;
        var attempts = new AttemptCounter();
        await using var sp = Transport(attempts, _ => { }, ConnectingWith((_, ct) =>
            Interlocked.Increment(ref dials) == 1 ? throw RelayUnavailable() : ConnectToAsync(relay, ct)));

        var result = await SendAsync(sp.GetRequiredService<IDidCommTransport>(), $"http://{PublicHost}/inbox");

        result.Accepted.Should().BeTrue("the relay was back for the second attempt");
        dials.Should().Be(2);
        attempts.Count.Should().Be(2);
    }

    [Fact]
    public async Task A_lasting_transport_failure_of_the_hosts_own_callback_is_retried_and_counted()
    {
        var dials = 0;
        var attempts = new AttemptCounter();
        await using var sp = Transport(attempts, _ => { }, ConnectingWith((_, _) =>
        {
            Interlocked.Increment(ref dials);
            throw RelayUnavailable();
        }));

        await AssertRetriedAndCountedAsync(sp.GetRequiredService<IDidCommTransport>(), $"http://{PublicHost}/inbox", attempts);

        dials.Should().Be(AllAttempts, "the first send dialled on every attempt, and the second did not dial");
    }

    [Fact]
    public async Task A_refusal_by_the_public_guard_in_the_hosts_own_callback_is_tried_once_and_not_counted()
    {
        await using var peer = new StandInProxy(Answer("unused"));
        var guard = new OutboundEndpointGuard(AllowingOnly("127.0.0.1"));
        var dials = 0;
        var attempts = new AttemptCounter();
        await using var sp = Transport(attempts, _ => { }, ConnectingWith(async (context, ct) =>
        {
            Interlocked.Increment(ref dials);
            return new NetworkStream(await guard.ConnectAsync(context.DnsEndPoint, ct), ownsSocket: true);
        }));
        var transport = sp.GetRequiredService<IDidCommTransport>();

        await AssertTriedOnceAndNotCountedAsync(transport, "http://10.0.0.1/inbox", attempts);
        dials.Should().Be(AllAttempts + 1, "the host's callback made each attempt");

        (await SendAsync(transport, $"http://127.0.0.1:{peer.Port}/inbox")).Accepted.Should().BeTrue("the refusals must not block another destination");
    }

    // ----- not refusals -------------------------------------------------------------------------

    [Fact]
    public async Task A_refused_connection_is_retried_and_counted()
    {
        var attempts = new AttemptCounter();
        await using var sp = Transport(attempts, o => o.OutboundEndpointPolicy = AllowingOnly("127.0.0.1"));

        await AssertRetriedAndCountedAsync(sp.GetRequiredService<IDidCommTransport>(), $"http://127.0.0.1:{ClosedLoopbackPort()}/inbox", attempts);
    }

    [Fact]
    public async Task An_unreachable_proxy_is_retried_and_counted()
    {
        var attempts = new AttemptCounter();
        await using var sp = Transport(attempts, o => o.TrustedProxy = new WebProxy(new Uri($"http://127.0.0.1:{ClosedLoopbackPort()}")));

        await AssertRetriedAndCountedAsync(sp.GetRequiredService<IDidCommTransport>(), $"https://{PublicHost}/inbox", attempts);
    }

    [Fact]
    public async Task A_name_that_does_not_resolve_is_retried_and_counted()
    {
        // The exception .NET throws for a failed lookup, without asking a real resolver.
        var attempts = new AttemptCounter();
        await using var sp = Transport(attempts, _ => { }, Handler(_ => throw new HttpRequestException(
            HttpRequestError.NameResolutionError, "not known", new SocketException((int)SocketError.HostNotFound))));

        await AssertRetriedAndCountedAsync(sp.GetRequiredService<IDidCommTransport>(), "https://peer.example/inbox", attempts);
    }

    [Fact]
    public async Task An_attempt_that_runs_out_of_time_is_retried_and_counted()
    {
        // The handler never answers, so each attempt ends when RequestTimeout does, however slow the machine.
        var attempts = new AttemptCounter();
        await using var sp = Transport(
            attempts,
            o => o.RequestTimeout = TimeSpan.FromMilliseconds(50),
            Handler(ct => Task.Delay(Timeout.InfiniteTimeSpan, ct)));

        await AssertRetriedAndCountedAsync(sp.GetRequiredService<IDidCommTransport>(), "https://peer.example/inbox", attempts);
    }

    [Fact]
    public async Task An_attempt_the_client_itself_cancels_is_retried_and_not_counted()
    {
        // What HttpClient throws when its own Timeout ends an attempt before RequestTimeout does.
        var attempts = new AttemptCounter();
        await using var sp = Transport(attempts, _ => { }, Handler(_ => throw new TaskCanceledException("the client's own timeout", new TimeoutException())));

        var transport = sp.GetRequiredService<IDidCommTransport>();

        var first = await AttemptsOfAFailedSendAsync(transport, "https://peer.example/inbox", attempts);
        var second = await AttemptsOfAFailedSendAsync(transport, "https://peer.example/inbox", attempts);

        first.Should().Be(AllAttempts, "the first attempt and every retry");
        second.Should().Be(AllAttempts, "the breaker counts no cancelled attempt, so it is still closed");
    }

    // ----- support ------------------------------------------------------------------------------

    private static OutboundEndpointPolicy AllowingOnly(string host) => new() { AllowedHosts = { host } };

    /// <summary>What a host's own connect callback might throw when its relay is down for a moment.</summary>
    private static TransportException RelayUnavailable() => new("Relay unavailable", httpStatusCode: 503, scheme: "https");

    /// <summary>Keep the client's real handler, and replace its connect callback the way a host does.</summary>
    private static Action<IServiceCollection> ConnectingWith(Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>> connect) =>
        services => services.AddHttpClient(HttpDidCommTransport.HttpClientName).UseSocketsHttpHandler((h, _) => h.ConnectCallback = connect);

    /// <summary>A connection to <paramref name="peer"/>, whatever the request's destination is.</summary>
    private static async ValueTask<Stream> ConnectToAsync(StandInProxy peer, CancellationToken ct)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(IPAddress.Loopback, peer.Port, ct);
        return new NetworkStream(socket, ownsSocket: true);
    }

    /// <summary>
    /// Read a SOCKS5 greeting and request (RFC 1928 §3, §4) and answer the request with
    /// <paramref name="reply"/>. The version byte of the greeting was already read by the stand-in.
    /// </summary>
    private static async Task RefuseSocks5Async(StandInConnection c, byte reply)
    {
        await ReadAsync(c, await ReadByteAsync(c)); // the offered methods
        await c.WriteAsync(new byte[] { 5, 0 }); // "no authentication"
        await ReadAsync(c, 3); // version, command, reserved
        var address = await ReadByteAsync(c) switch
        {
            1 => 4,
            4 => 16,
            _ => await ReadByteAsync(c),
        };
        await ReadAsync(c, address + 2); // the address and the port
        await c.WriteAsync(new byte[] { 5, reply, 0, 1, 0, 0, 0, 0, 0, 0 });
    }

    private static async Task<byte> ReadByteAsync(StandInConnection c) => (await ReadAsync(c, 1))[0];

    private static async Task<byte[]> ReadAsync(StandInConnection c, int count)
    {
        var bytes = new byte[count];
        await c.Stream.ReadExactlyAsync(bytes, c.Stopping);
        return bytes;
    }

    /// <summary>A self-signed certificate for the stand-in, valid for the test only.</summary>
    private static X509Certificate2 LoopbackCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        // Windows' TLS needs a key loaded from a file or a PKCS#12 blob, not the one just created.
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), password: null);
    }

    /// <summary>Replace the client's own handler with one whose every request ends the way <paramref name="fail"/> does.</summary>
    private static Action<IServiceCollection> Handler(Func<CancellationToken, Task> fail) =>
        services => services.AddHttpClient(HttpDidCommTransport.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new FailingHandler(fail));

    private sealed class FailingHandler(Func<CancellationToken, Task> fail) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await fail(cancellationToken);
            throw new InvalidOperationException("The stub has to fail.");
        }
    }
}
