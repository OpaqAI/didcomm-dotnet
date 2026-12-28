using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using AwesomeAssertions;
using DidComm.InteropTests.Mediator;
using DidComm.InteropTests.Transports.Proxy;
using DidComm.Transports;
using DidComm.Transports.Http;
using Microsoft.Extensions.DependencyInjection;
using Polly;
using Xunit;
using static DidComm.InteropTests.Transports.Proxy.HttpTransportHarness;

namespace DidComm.InteropTests.Transports;

/// <summary>
/// The adversarial pass of #131 (FR-TRN-08): strangers choose the destinations and run the servers
/// behind them. What holds here rests partly on .NET and Polly internals, so an update of either can
/// break it without a change in this repository.
/// </summary>
public sealed class HttpTransportBreakerAdversarialTests
{
    private const string Mediator = "https://mediator.example/inbox";

    // ----- no stranger's address shares a breaker with a server it does not reach -----------------

    /// <summary>Spellings a stranger could try to get the breaker of somebody else's server with.</summary>
    private static readonly string[] Authorities =
    [
        "mediator.example", "MEDIATOR.example", "mediator.example:80", "mediator.example:", "mediator.example:443", "mediator.example:0",
        "user:pw@mediator.example", "mediator.example%2f@evil.example", "evil.example#@mediator.example", "evil.example?@mediator.example",
        "mediator.example.", "mediator.example\u3002", "mediator\u3002example", "mediator\uff0eexample", "mediator\uff61example",
        "\uff2dediator.example", "med\u00adiator.example", "medi\u200bator.example", "medi\u200dator.example",
        "b\u00fccher.example", "B\u00dcCHER.example", "bu\u0308cher.example", "xn--bcher-kva.example", "loopback", "localhost",
        "stra\u00dfe.example", "strasse.example", "xn--strae-oqa.example", "\u212aelvin.example", "kelvin.example",
        "127.0.0.1", "127.1", "0x7f000001", "2130706433", "127.0.0.1.", "\uff11\uff12\uff17.0.0.1", "2130706433\u00ad",
        "[::1]", "[0:0:0:0:0:0:0:1]", "[::1%251]", "[::1%252]", "[::ffff:127.0.0.1]", "[::ffff:7f00:1]", "[::127.0.0.1]",
    ];

    /// <summary>The same for the path and query.</summary>
    private static readonly string[] Targets =
    [
        "", "/", "/inbox", "/Inbox", "/inbox/", "//inbox", "/./inbox", "/a/../inbox", "/a/%2e%2e/inbox", "/a%2f..%2finbox", "\\inbox", "/%69nbox", "/inbox%20", "/inbox%00",
        "/inbox?", "/inbox?a", "/inbox?a=1", "/inbox?a=2", "/inbox%3fa=1", "/inbox#a", "/inbox?#a", "/inbox%23a", "/inbox;a", "/inb\u00e9x", "/inb%C3%A9x", "/inb%c3%a9x", "/inbe\u0301x",
    ];

    [Fact]
    public async Task Addresses_that_share_a_breaker_are_one_request_to_the_client()
    {
        var options = new HttpTransportOptions();
        var pipelines = new HttpDestinationPipelines(HttpResiliencePipelineFactory.Create(options), HttpResiliencePipelineFactory.Create(options, circuitBreaker: false)());
        var byBreaker = new Dictionary<ResiliencePipeline<HttpResponseMessage>, List<(string Authority, string Reached)>>();
        foreach (var authority in Authorities.Select(a => $"{a}/inbox").Concat(Targets.Select(t => $"mediator.example{t}")))
        {
            if (!Uri.TryCreate($"http://{authority}", UriKind.Absolute, out var uri) || await ReachedByTheClientAsync(uri) is not { } reached)
                continue;
            var pipeline = pipelines.For(uri);
            if (!byBreaker.TryGetValue(pipeline, out var spellings))
                byBreaker.Add(pipeline, spellings = []);
            spellings.Add((authority, reached));
        }

        byBreaker.Should().HaveCountGreaterThan(10, "precondition: most of these addresses can be sent to");
        byBreaker.Values.Should().Contain(s => s.Count > 5, "precondition: several spellings do share a breaker");
        foreach (var spellings in byBreaker.Values)
            spellings.Select(s => s.Reached).Distinct().Should().ContainSingle("{0} share a breaker", string.Join(", ", spellings));
    }

    // ----- forgetting a destination while a send to it is in flight -------------------------------

    [Fact]
    public async Task A_send_in_flight_ends_normally_after_its_destination_was_forgotten()
    {
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var endpoints = new ScriptedEndpoints(async (request, ct) =>
        {
            if (request.RequestUri!.Host != "mediator.example")
                return ScriptedEndpoints.Answer(202);
            if (!arrived.TrySetResult())
                return ScriptedEndpoints.Answer(503); // Every send to the mediator but the first.
            await answer.Task.WaitAsync(ct);
            return ScriptedEndpoints.Answer(202);
        });
        await using var sp = BuildScripted(endpoints);
        var transport = sp.GetRequiredService<IDidCommTransport>();
        var slow = SendAsync(transport, Mediator);
        await arrived.Task.WaitAsync(HangGuard);
        for (var i = 0; i < HttpDestinationPipelines.MaxDestinations; i++)
            await SendAsync(transport, $"https://stranger{i}.example/inbox");
        for (var i = 0; i < 3; i++)
            await SendExpectingFailureAsync(transport, Mediator);
        endpoints.PostsTo("mediator.example").Should().Be(3, "precondition: the forgotten destination has a new breaker, and two failures opened it");

        answer.SetResult();
        var sent = await Record.ExceptionAsync(() => slow);

        sent.Should().BeNull("the send holds the pipeline it started with");
        await SendExpectingFailureAsync(transport, Mediator);
        endpoints.PostsTo("mediator.example").Should().Be(3, "the old send's success does not close the new breaker");
    }

    // ----- what 256 breakers keep alive -----------------------------------------------------------

    [Fact]
    public async Task A_breaker_does_not_keep_the_ambient_state_of_the_send_that_created_it()
    {
        // Polly starts a task for every breaker. Before Polly 8.9.0 it ran in the execution context of
        // the send that built the breaker, so each remembered destination kept that send's
        // AsyncLocal values (in a web host: the request's) for as long as it was remembered.
        var endpoints = new ScriptedEndpoints(_ => ScriptedEndpoints.Answer(503));
        await using var sp = BuildScripted(endpoints);
        var transport = sp.GetRequiredService<IDidCommTransport>();
        await SendExpectingFailureAsync(transport, "https://first.example/inbox"); // Creates the named client.

        var state = await SendWithAmbientStateAsync(transport);

        (await CollectedAsync([state])).Should().BeTrue();
        await SendExpectingFailureAsync(transport, Mediator);
        await SendExpectingFailureAsync(transport, Mediator);
        endpoints.PostsTo("mediator.example").Should().Be(2, "the breaker was alive all along: it counted the first failure, and the second opened it");

        [MethodImpl(MethodImplOptions.NoInlining)]
        static async Task<WeakReference> SendWithAmbientStateAsync(IDidCommTransport transport)
        {
            var ambient = new AsyncLocal<object?> { Value = new object() };
            var state = new WeakReference(ambient.Value);
            await SendExpectingFailureAsync(transport, Mediator);
            ambient.Value = null;
            return state;
        }
    }

    [Theory]
    [InlineData("refuses the connection")]
    [InlineData("closes without an answer")]
    [InlineData("never answers")]
    public async Task A_breaker_does_not_keep_the_request_of_a_send_that_got_no_answer(string server)
    {
        // These failures reach the breaker as exceptions, which nothing here cuts down.
        await using var peer = new StandInProxy(server == "never answers" ? c => Task.Delay(Timeout.Infinite, c.Stopping) : null);
        var endpoint = server == "refuses the connection" ? $"http://127.0.0.1:{ClosedLoopbackPort()}/inbox" : peer.Address() + "inbox";
        var requests = new ConcurrentQueue<WeakReference>();
        await using var sp = Build(
            o =>
            {
                QuickToOpen(o);
                o.OutboundEndpointPolicy = new OutboundEndpointPolicy { AllowedHosts = { "127.0.0.1" } };
                if (server == "never answers")
                    o.RequestTimeout = TimeSpan.FromMilliseconds(100); // However late it fires, the send fails.
            },
            services => services.AddHttpClient(HttpDidCommTransport.HttpClientName).AddHttpMessageHandler(() => new RequestObserver(requests)));
        var transport = sp.GetRequiredService<IDidCommTransport>();

        await FailOnceAsync(transport, endpoint);

        requests.Should().HaveCount(2, "one attempt: its request and the request's payload");
        (await CollectedAsync(requests)).Should().BeTrue();
        await SendExpectingFailureAsync(transport, endpoint);
        await SendExpectingFailureAsync(transport, endpoint);
        requests.Should().HaveCount(4, "the breaker was alive all along: it counted the first failure, and the second opened it");

        [MethodImpl(MethodImplOptions.NoInlining)]
        static async Task FailOnceAsync(IDidCommTransport transport, string endpoint) => await SendExpectingFailureAsync(transport, endpoint);
    }

    // ----- helpers --------------------------------------------------------------------------------

    /// <summary>Two failures open a breaker, for longer than any test takes.</summary>
    private static void QuickToOpen(HttpTransportOptions options)
    {
        options.CircuitBreakerFailureThreshold = 2;
        options.CircuitBreakerOpenDuration = TimeSpan.FromMinutes(30);
    }

    private static ServiceProvider BuildScripted(ScriptedEndpoints endpoints) => Build(
        QuickToOpen,
        services => services.AddHttpClient(HttpDidCommTransport.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => endpoints));

    /// <summary>Whether everything in <paramref name="objects"/> is collected before the hang guard ends.</summary>
    private static async Task<bool> CollectedAsync(IReadOnlyCollection<WeakReference> objects)
    {
        var waited = Stopwatch.StartNew();
        while (objects.Any(o => o.IsAlive))
        {
            if (waited.Elapsed > HangGuard)
                return false;
            GC.Collect();
            GC.WaitForPendingFinalizers();
            await Task.Delay(1);
        }
        return true;
    }

    /// <summary>
    /// The host and port <see cref="SocketsHttpHandler"/> connects to for <paramref name="uri"/>, and
    /// the request line and <c>Host</c> header it sends there, both without a proxy and with one that
    /// some spellings bypass; <c>null</c> when it cannot send to that address.
    /// </summary>
    private static async Task<string?> ReachedByTheClientAsync(Uri uri)
    {
        // A bypass list is matched against the address as written, so it can tell two spellings of one
        // host apart. It bypasses local names too.
        var proxy = new WebProxy("http://proxy.example:3128", BypassOnLocal: true, ["^http://xn--", @"^http://mediator\.example$"]);
        return await ReachedByTheClientAsync(uri, proxy: null) is { } direct && await ReachedByTheClientAsync(uri, proxy) is { } routed
            ? $"{direct}; with a proxy: {routed}"
            : null;
    }

    private static async Task<string?> ReachedByTheClientAsync(Uri uri, WebProxy? proxy)
    {
        string? connectedTo = null;
        var wire = new RecordingServer();
        using var handler = new SocketsHttpHandler
        {
            UseProxy = proxy is not null,
            Proxy = proxy,
            ConnectCallback = (context, _) =>
            {
                connectedTo = $"{context.DnsEndPoint.Host} port {context.DnsEndPoint.Port}";
                return ValueTask.FromResult<Stream>(wire);
            },
        };
        using var client = new HttpClient(handler);
        try
        {
            using var response = await client.PostAsync(uri, content: null).WaitAsync(HangGuard);
        }
        catch (UriFormatException)
        {
            return null;
        }
        var lines = wire.Received.Split("\r\n");
        return $"{connectedTo}, {lines[0]}, {lines.Single(l => l.StartsWith("Host: ", StringComparison.Ordinal))}";
    }

    private sealed class RequestObserver(ConcurrentQueue<WeakReference> requests) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            requests.Enqueue(new WeakReference(request));
            requests.Enqueue(new WeakReference(request.Content));
            return base.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>The other end of a connection, in memory: it records what it gets and answers 202.</summary>
    private sealed class RecordingServer : MemoryStream
    {
        private readonly MemoryStream _received = new();
        private readonly MemoryStream _answer = new(Encoding.ASCII.GetBytes("HTTP/1.1 202 Accepted\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
        private readonly TaskCompletionSource _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Received => Encoding.ASCII.GetString(_received.ToArray());

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _received.Write(buffer.Span);
            _asked.TrySetResult();
            return ValueTask.CompletedTask;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await _asked.Task.WaitAsync(cancellationToken);
            return _answer.Read(buffer.Span);
        }
    }
}
