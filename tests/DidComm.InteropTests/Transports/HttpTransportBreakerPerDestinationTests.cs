using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using AwesomeAssertions;
using DidComm.Exceptions;
using DidComm.InteropTests.Mediator;
using DidComm.InteropTests.Transports.Proxy;
using DidComm.Transports;
using DidComm.Transports.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Polly;
using Xunit;
using static DidComm.InteropTests.Transports.Proxy.HttpTransportHarness;

namespace DidComm.InteropTests.Transports;

/// <summary>
/// FR-TRN-08: the HTTP transport has one circuit breaker per destination (an endpoint address: scheme,
/// host, port, path and query), so a failing address stops only the sends to itself; and what the
/// transport remembers about the destinations strangers choose is bounded, in number and in size.
/// </summary>
/// <remarks>
/// The tests read attempts made and destinations reached, not the type of a failed send's exception.
/// Unless a case says otherwise a breaker opens after two failures and stays open for minutes, so no
/// result depends on the machine's speed.
/// </remarks>
public sealed class HttpTransportBreakerPerDestinationTests
{
    private const string Peer = "https://peer.example/inbox";
    private const string Other = "https://other.example/inbox";

    // ----- one breaker per destination ----------------------------------------------------------

    [Theory]
    [InlineData("refuses connections")]
    [InlineData("answers 503")]
    public async Task A_dead_peer_does_not_stop_sends_to_a_healthy_destination(string peer)
    {
        await using var healthy = await LoopbackEndpoint.StartAsync(202);
        await using var failing = await LoopbackEndpoint.StartAsync(503);
        var dead = peer == "answers 503" ? failing.At("/inbox").AbsoluteUri : $"http://127.0.0.1:{ClosedLoopbackPort()}/inbox";
        var attempts = new AttemptCounter();
        // The breaker settings are the defaults: five failures open it.
        await using var sp = Build(
            o =>
            {
                o.MaxRetryAttempts = 3;
                o.OutboundEndpointPolicy = new OutboundEndpointPolicy { AllowedHosts = { "127.0.0.1" } };
            },
            services => CountAttempts(services, attempts));
        var transport = sp.GetRequiredService<IDidCommTransport>();
        for (var i = 0; i < 2; i++)
            await SendExpectingFailureAsync(transport, dead);
        attempts.Count.Should().BeGreaterThanOrEqualTo(5, "precondition: enough failures to open a breaker");

        var result = await Record.ExceptionAsync(() => SendAsync(transport, healthy.At("/didcomm").AbsoluteUri));

        result.Should().BeNull("the healthy destination has a breaker of its own");
        healthy.Posts.Should().Be(1);
    }

    [Fact]
    public async Task An_open_breaker_stops_every_send_to_its_destination()
    {
        var endpoints = new ScriptedEndpoints(_ => ScriptedEndpoints.Answer(503));
        await using var sp = BuildScripted(endpoints);
        var transport = sp.GetRequiredService<IDidCommTransport>();
        await OpenBreakerAsync(transport, Peer);

        await SendExpectingFailureAsync(transport, Peer);
        await SendExpectingFailureAsync(transport, Peer);

        endpoints.Posts.Should().HaveCount(2, "the two failures opened the breaker, and nothing was attempted after them");
    }

    [Fact]
    public async Task One_success_in_the_window_keeps_the_breaker_closed()
    {
        var status = 202;
        var endpoints = new ScriptedEndpoints(_ => ScriptedEndpoints.Answer(status));
        await using var sp = BuildScripted(endpoints);
        var transport = sp.GetRequiredService<IDidCommTransport>();
        await SendAsync(transport, Peer);
        status = 503;

        for (var i = 0; i < 5; i++)
            await SendExpectingFailureAsync(transport, Peer);

        endpoints.Posts.Should().HaveCount(6, "the breaker opens only when every attempt in the window failed");
    }

    // ----- what one destination is --------------------------------------------------------------

    [Theory]
    [InlineData("https://Example.COM/inbox", "https://example.com/inbox")]
    [InlineData("https://example.com:443/inbox", "https://example.com/inbox")]
    [InlineData("https://user:pw@example.com/inbox", "https://example.com/inbox")]
    [InlineData("https://example.com/inbox?a=1#x", "https://example.com/inbox?a=1#y")]
    [InlineData("https://example.com", "https://example.com/")]
    [InlineData("https://example.com/a/../inbox", "https://example.com/inbox")]
    [InlineData("https://2130706433/inbox", "https://127.0.0.1/inbox")]
    [InlineData("https://[0:0:0:0:0:0:0:1]/inbox", "https://[::1]/inbox")]
    public async Task Spellings_of_one_destination_share_a_breaker(string failed, string sameDestination)
    {
        var endpoints = new ScriptedEndpoints(_ => ScriptedEndpoints.Answer(503));
        await using var sp = BuildScripted(endpoints);
        var transport = sp.GetRequiredService<IDidCommTransport>();
        await OpenBreakerAsync(transport, failed);

        await SendExpectingFailureAsync(transport, sameDestination);

        endpoints.Posts.Should().HaveCount(2, "'{0}' is the destination '{1}' already failed at", sameDestination, failed);
    }

    [Theory]
    [InlineData("https://example.com/inbox", "https://example.com:8443/inbox")]
    [InlineData("https://example.com/inbox", "http://example.com:443/inbox")]
    [InlineData("https://example.com/inbox", "https://www.example.com/inbox")]
    [InlineData("https://example.com./inbox", "https://example.com/inbox")] // The client sends the dot in the Host header.
    [InlineData("https://localhost/inbox", "https://127.0.0.1/inbox")]
    [InlineData("https://bücher.example/inbox", "https://xn--bcher-kva.example/inbox")] // A proxy's bypass list can tell them apart.
    [InlineData("https://[fe80::1%251]/inbox", "https://[fe80::1%252]/inbox")] // Two networks, so two servers.
    [InlineData("https://example.com/inbox", "https://example.com/another")]
    [InlineData("https://example.com/inbox", "https://example.com/Inbox")]
    [InlineData("https://example.com/inbox", "https://example.com/inbox/")]
    [InlineData("https://example.com/inbox", "https://example.com/inbox?a=1")]
    [InlineData("https://example.com/inbox?a=1", "https://example.com/inbox?a=2")]
    public async Task Another_port_scheme_host_path_or_query_has_its_own_breaker(string failed, string anotherDestination)
    {
        // As written: Uri's own equality ignores an IPv6 zone.
        var endpoints = new ScriptedEndpoints(request => ScriptedEndpoints.Answer(request.RequestUri!.OriginalString == failed ? 503 : 202));
        await using var sp = BuildScripted(endpoints);
        var transport = sp.GetRequiredService<IDidCommTransport>();
        await OpenBreakerAsync(transport, failed);
        await SendExpectingFailureAsync(transport, failed);
        endpoints.Posts.Should().HaveCount(2, "precondition: the breaker of the failed destination is open");

        var sent = await Record.ExceptionAsync(() => SendAsync(transport, anotherDestination));

        sent.Should().BeNull();
        endpoints.Posts.Should().HaveCount(3);
        endpoints.Posts[2].Uri.OriginalString.Should().Be(anotherDestination);
    }

    // ----- redirects and the trusted proxy ------------------------------------------------------

    [Fact]
    public async Task Failures_behind_a_307_open_the_breaker_of_the_address_it_points_to()
    {
        var endpoints = new ScriptedEndpoints(request => request.RequestUri!.AbsoluteUri switch
        {
            "https://peer.example/moved" => ScriptedEndpoints.Answer(307, Other),
            Other => ScriptedEndpoints.Answer(503),
            _ => ScriptedEndpoints.Answer(202),
        });
        await using var sp = BuildScripted(endpoints);
        var transport = sp.GetRequiredService<IDidCommTransport>();
        await OpenBreakerAsync(transport, "https://peer.example/moved");
        Reached().Should().Equal("peer.example", "other.example", "peer.example", "other.example");

        await SendExpectingFailureAsync(transport, Other);
        Reached().Should().HaveCount(4, "the redirects' target failed twice, so a direct send to it is not attempted either");

        await SendExpectingFailureAsync(transport, "https://peer.example/moved");
        Reached().Skip(4).Should().Equal(["peer.example"], "the redirecting address never failed, so it is still asked, and its redirect is stopped at the open breaker");

        IEnumerable<string> Reached() => endpoints.Posts.Select(p => p.Uri.Host);
    }

    [Fact]
    public async Task Through_a_trusted_proxy_a_failing_destination_does_not_stop_another()
    {
        const string Failing = "http://203.0.113.10/inbox";
        const string Healthy = "http://203.0.113.11/inbox";
        await using var proxy = new StandInProxy(async c =>
        {
            await c.Stream.ReadExactlyAsync(new byte[1], c.Stopping);
            await c.StatusAsync(c.RequestLine.Contains(Failing, StringComparison.Ordinal) ? "503 Service Unavailable" : "202 Accepted", "Connection: close");
        });
        await using var sp = Build(o =>
        {
            QuickToOpen(o);
            o.TrustedProxy = new WebProxy(proxy.Address());
        });
        var transport = sp.GetRequiredService<IDidCommTransport>();
        await OpenBreakerAsync(transport, Failing);
        await SendExpectingFailureAsync(transport, Failing);

        var healthy = await Record.ExceptionAsync(() => SendAsync(transport, Healthy));

        healthy.Should().BeNull("the breaker belongs to the destination, not to the proxy");
        proxy.Requests.Should().Equal($"POST {Failing} HTTP/1.1", $"POST {Failing} HTTP/1.1", $"POST {Healthy} HTTP/1.1");
    }

    [Fact]
    public async Task With_the_trusted_proxy_down_each_destination_is_tried_until_its_own_breaker_opens()
    {
        var attempts = new AttemptCounter();
        await using var sp = Build(
            o =>
            {
                QuickToOpen(o);
                o.TrustedProxy = new WebProxy($"http://127.0.0.1:{ClosedLoopbackPort()}");
            },
            services => CountAttempts(services, attempts));
        var transport = sp.GetRequiredService<IDidCommTransport>();
        await OpenBreakerAsync(transport, "http://203.0.113.10/inbox");
        await SendExpectingFailureAsync(transport, "http://203.0.113.10/inbox");
        attempts.Count.Should().Be(2, "precondition: the first destination's breaker is open");

        await SendExpectingFailureAsync(transport, "http://203.0.113.11/inbox");

        attempts.Count.Should().Be(3, "the second destination is still tried");
    }

    [Fact]
    public async Task A_failing_proxy_does_not_block_a_spelling_of_the_host_that_bypasses_it()
    {
        // One host in two spellings. The bypass list matches the address as written, so the client
        // sends the first through the proxy and the second straight to the server.
        const string Proxied = "http://bücher.example";
        const string Direct = "http://xn--bcher-kva.example";
        await using var proxy = new StandInProxy(c => AnswerAsync(c, "503 Service Unavailable"));
        await using var server = new StandInProxy(c => AnswerAsync(c, "202 Accepted"));
        await using var sp = Build(
            o =>
            {
                QuickToOpen(o);
                o.OutboundEndpointPolicy = new OutboundEndpointPolicy { ResolveDnsNames = false };
                o.TrustedProxy = new WebProxy("http://proxy.example:3128", BypassOnLocal: false, [@"^http://xn--bcher-kva\.example$"]);
            },
            services => services.AddHttpClient(HttpDidCommTransport.HttpClientName).UseSocketsHttpHandler((handler, _) =>
                handler.ConnectCallback = async (context, ct) =>
                {
                    var to = context.DnsEndPoint.Host == "proxy.example" ? proxy : server;
                    var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                    await socket.ConnectAsync(IPAddress.Loopback, to.Port, ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }));
        var transport = sp.GetRequiredService<IDidCommTransport>();
        await SendExpectingFailureAsync(transport, Proxied + "/a");
        await SendAsync(transport, Direct + "/b");
        await SendExpectingFailureAsync(transport, Proxied + "/a");

        var direct = await Record.ExceptionAsync(() => SendAsync(transport, Direct + "/a"));
        await SendExpectingFailureAsync(transport, Proxied + "/a");

        direct.Should().BeNull("only the proxy failed, and this address does not go through it");
        server.Requests.Should().Equal("POST /b HTTP/1.1", "POST /a HTTP/1.1");
        proxy.Requests.Should().HaveCount(2, "the third proxied send is stopped at its own open breaker");

        static async Task AnswerAsync(StandInConnection c, string status)
        {
            await c.Stream.ReadExactlyAsync(new byte[1], c.Stopping);
            await c.StatusAsync(status, "Connection: close");
        }
    }

    // ----- somebody else's server ----------------------------------------------------------------

    [Theory]
    [InlineData("https://mediator.example/failing")]
    [InlineData("https://stranger.example/redirects-there")]
    public async Task A_failing_address_a_stranger_chose_on_the_mediators_server_does_not_block_its_inbox(string strangersEndpoint)
    {
        var endpoints = new ScriptedEndpoints(request => request.RequestUri!.AbsoluteUri switch
        {
            "https://mediator.example/failing" => ScriptedEndpoints.Answer(503),
            "https://stranger.example/redirects-there" => ScriptedEndpoints.Answer(307, "https://mediator.example/failing"),
            _ => ScriptedEndpoints.Answer(202),
        });
        await using var sp = BuildScripted(endpoints);
        var transport = sp.GetRequiredService<IDidCommTransport>();
        for (var i = 0; i < 3; i++)
        {
            await SendAsync(transport, Other); // A busy host: sends elsewhere succeed all the time.
            await SendExpectingFailureAsync(transport, strangersEndpoint);
        }

        var sent = await Record.ExceptionAsync(() => SendAsync(transport, "https://mediator.example/inbox"));

        sent.Should().BeNull();
        endpoints.Posts[^1].Uri.AbsoluteUri.Should().Be("https://mediator.example/inbox");
    }

    [Fact]
    public async Task An_address_a_healthy_server_cuts_the_connection_on_does_not_block_its_inbox()
    {
        // Kestrel does this to an address over its limit while the client is still sending.
        await using var server = new StandInProxy(async c =>
        {
            if (!c.RequestLine.StartsWith("POST /inbox ", StringComparison.Ordinal))
                return;
            await c.Stream.ReadExactlyAsync(new byte[1], c.Stopping);
            await c.StatusAsync("202 Accepted", "Connection: close");
        });
        await using var sp = Build(o =>
        {
            QuickToOpen(o);
            o.OutboundEndpointPolicy = new OutboundEndpointPolicy { AllowedHosts = { "127.0.0.1" } };
        });
        var transport = sp.GetRequiredService<IDidCommTransport>();
        for (var i = 0; i < 3; i++)
            await SendExpectingFailureAsync(transport, server.Address() + new string('a', 9000));

        var sent = await Record.ExceptionAsync(() => SendAsync(transport, server.Address() + "inbox"));

        sent.Should().BeNull();
        server.Requests.Should().EndWith("POST /inbox HTTP/1.1");
    }

    // ----- the table of destinations ------------------------------------------------------------

    [Fact]
    public void Threads_asking_for_the_same_new_destination_get_the_same_pipeline()
    {
        var newPipeline = HttpResiliencePipelineFactory.Create(new HttpTransportOptions());
        var got = new ResiliencePipeline<HttpResponseMessage>?[8];
        var askers = new Thread[got.Length];
        var builds = 0;
        var overlapped = false;
        using var building = new ManualResetEventSlim();
        var pipelines = new HttpDestinationPipelines(withoutBreaker: newPipeline(), build: () =>
        {
            if (Interlocked.Increment(ref builds) == 1)
            {
                // Hold the first build until every other thread has asked too: each of them waits for
                // this one, or (the defect) one of them builds a second pipeline.
                building.Set();
                overlapped = SpinWait.SpinUntil(
                    () => Volatile.Read(ref builds) > 1 || askers.Skip(1).All(t => t.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin)),
                    HangGuard);
            }
            return newPipeline();
        });
        for (var i = 0; i < askers.Length; i++)
        {
            var index = i;
            askers[i] = new Thread(() => got[index] = pipelines.For(new Uri(Peer))) { IsBackground = true };
        }

        askers[0].Start();
        var started = building.Wait(HangGuard);
        foreach (var asker in askers.Skip(1))
            asker.Start();
        var ended = askers.All(t => t.Join(HangGuard));

        (started && overlapped && ended).Should().BeTrue("precondition: all threads asked while the first pipeline was being built");
        got.Should().NotContainNulls().And.OnlyContain(p => ReferenceEquals(p, got[0]));
        builds.Should().Be(1);
        pipelines.Count.Should().Be(1);
    }

    [Fact]
    public void At_the_cap_the_least_recently_used_destination_is_forgotten()
    {
        const int Cap = 256;
        var pipelines = NewTable();
        var first = Enumerable.Range(0, Cap).Select(i => pipelines.For(Destination(i))).ToArray();
        pipelines.Count.Should().Be(Cap);
        pipelines.For(Destination(0)).Should().BeSameAs(first[0]);

        var added = pipelines.For(Destination(Cap));

        pipelines.Count.Should().Be(Cap, "a new destination takes the place of another");
        pipelines.For(Destination(Cap)).Should().BeSameAs(added);
        pipelines.For(Destination(0)).Should().BeSameAs(first[0], "it was added first but used since");
        for (var i = 2; i < Cap; i++)
            pipelines.For(Destination(i)).Should().BeSameAs(first[i], "destination {0} was used after destination 1", i);
        pipelines.For(Destination(1)).Should().NotBeSameAs(first[1], "it was the least recently used, so it was forgotten");
        pipelines.Count.Should().Be(Cap);
    }

    [Fact]
    public async Task A_forgotten_destination_is_tried_again_even_when_its_breaker_was_open()
    {
        var peer = new Uri(Peer);
        var endpoints = new ScriptedEndpoints(request => ScriptedEndpoints.Answer(request.RequestUri == peer ? 503 : 202));
        await using var sp = BuildScripted(endpoints);
        var transport = sp.GetRequiredService<IDidCommTransport>();
        await OpenBreakerAsync(transport, Peer);
        await SendExpectingFailureAsync(transport, Peer);
        endpoints.PostsTo(peer.Host).Should().Be(2, "precondition: the breaker is open");

        for (var i = 0; i < HttpDestinationPipelines.MaxDestinations; i++)
            (await SendAsync(transport, Destination(i).AbsoluteUri)).Accepted.Should().BeTrue();
        await SendExpectingFailureAsync(transport, Peer);

        endpoints.PostsTo(peer.Host).Should().Be(3, "the breaker was forgotten with its destination");
    }

    // ----- destinations that are not remembered -------------------------------------------------

    [Fact]
    public void A_destination_that_is_too_long_is_not_remembered()
    {
        var pipelines = NewTable();

        foreach (var address in new[] { $"https://{HostOfLength(256)}/inbox", AddressWithTarget(2049), AddressWithQuery(2049) })
        {
            pipelines.For(new Uri(address));
            pipelines.Count.Should().Be(0);
        }

        foreach (var address in new[] { $"https://{HostOfLength(255)}/inbox", AddressWithTarget(2048), AddressWithQuery(2048) })
        {
            var longest = new Uri(address);
            pipelines.For(longest).Should().BeSameAs(pipelines.For(longest), "255 characters is the longest host that is remembered, and 2,048 the longest path and query");
        }
        pipelines.Count.Should().Be(3);
    }

    [Theory]
    [InlineData("host too long")]
    [InlineData("path and query too long")]
    public async Task A_destination_that_is_not_remembered_has_no_breaker_not_even_within_one_send(string what)
    {
        var posts = 0;
        var endpoints = new ScriptedEndpoints(_ => ScriptedEndpoints.Answer(++posts == 3 ? 202 : 503));
        await using var sp = BuildScripted(endpoints, o => o.MaxRetryAttempts = 3); // Two failures open a breaker.
        var transport = sp.GetRequiredService<IDidCommTransport>();
        var endpoint = what == "host too long" ? $"https://{HostOfLength(256)}/inbox" : AddressWithQuery(2049);

        var first = await Record.ExceptionAsync(() => SendAsync(transport, endpoint));

        first.Should().BeNull("the third attempt was accepted, and no breaker may stop the send before it");
        endpoints.Posts.Should().HaveCount(3);
        for (var i = 0; i < 2; i++)
            await SendExpectingFailureAsync(transport, endpoint);
        endpoints.Posts.Should().HaveCount(3 + 4 + 4, "each send makes all its attempts, however many failed before it");
    }

    [Fact]
    public async Task An_attempt_at_a_destination_that_is_not_remembered_still_times_out()
    {
        var endpoints = new ScriptedEndpoints(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct); // Until the transport gives this attempt up.
            return ScriptedEndpoints.Answer(202);
        });
        await using var sp = BuildScripted(endpoints, o => o.RequestTimeout = TimeSpan.FromMilliseconds(100));
        var transport = sp.GetRequiredService<IDidCommTransport>();

        // Without a timeout this send would hang until the harness's guard, which fails the test.
        await SendExpectingFailureAsync(transport, AddressWithQuery(2049));
    }

    [Fact]
    public async Task A_send_to_a_host_without_an_ASCII_form_fails_with_the_clients_own_error()
    {
        var attempts = new AttemptCounter();
        await using var sp = Build(QuickToOpen, services => CountAttempts(services, attempts));
        var transport = sp.GetRequiredService<IDidCommTransport>();
        var endpoint = $"https://{UnmappableHost}/inbox";
        using var client = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpDidCommTransport.HttpClientName);
        var clients = await Record.ExceptionAsync(() => client.PostAsync(endpoint, content: null));
        clients.Should().NotBeNull("precondition: the client cannot send to this host");

        var thrown = await SendExpectingFailureAsync(transport, endpoint);

        attempts.Count.Should().Be(2, "the transport handed the request to its client, as the first send here did directly");
        Chain(thrown).Select(e => e.Message).Should().Contain(clients!.Message);
    }

    // ----- what a breaker keeps -----------------------------------------------------------------

    [Fact]
    public async Task A_breaker_keeps_neither_the_request_nor_the_answer_of_a_failed_send()
    {
        var messages = new ConcurrentQueue<WeakReference>();
        var endpoints = new ScriptedEndpoints(request =>
        {
            var answer = ScriptedEndpoints.Answer(503);
            answer.RequestMessage = request;
            messages.Enqueue(new WeakReference(request));
            messages.Enqueue(new WeakReference(answer));
            return answer;
        });
        await using var sp = BuildScripted(endpoints);
        var transport = sp.GetRequiredService<IDidCommTransport>();

        await FailOnceAsync(transport);
        var waited = Stopwatch.StartNew();
        while (messages.Any(m => m.IsAlive) && waited.Elapsed < HangGuard)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            await Task.Delay(1);
        }

        messages.Should().HaveCount(2).And.OnlyContain(m => !m.IsAlive);
        await SendExpectingFailureAsync(transport, Peer);
        await SendExpectingFailureAsync(transport, Peer);
        endpoints.Posts.Should().HaveCount(2, "the breaker was alive all along: it counted the first failure, and the second opened it");

        [MethodImpl(MethodImplOptions.NoInlining)]
        static async Task FailOnceAsync(IDidCommTransport transport) => await SendExpectingFailureAsync(transport, Peer);
    }

    [Fact]
    public async Task The_table_does_not_keep_an_address_as_it_was_written()
    {
        // User info and a fragment are not part of the key, so nothing limits their length: a stranger
        // could otherwise make each remembered destination hold a text of any size.
        var pipelines = NewTable();

        var written = Remember(pipelines);
        var waited = Stopwatch.StartNew();
        while (written.Any(w => w.IsAlive) && waited.Elapsed < HangGuard)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            await Task.Delay(1);
        }

        written.Should().OnlyContain(w => !w.IsAlive);
        pipelines.Count.Should().Be(1, "the destination itself is still remembered");
        GC.KeepAlive(pipelines);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static WeakReference[] Remember(HttpDestinationPipelines pipelines)
        {
            var destination = new Uri($"https://{new string('u', 5000)}@peer.example/inbox#{new string('f', 5000)}");
            pipelines.For(destination);
            return [new WeakReference(destination), new WeakReference(destination.OriginalString)];
        }
    }

    [Fact]
    public async Task An_answer_that_cannot_be_disposed_is_still_judged_by_its_status_403()
    {
        // The stream fails like a lost connection does. That must not turn a refusal into a failure
        // that is retried: the server has already judged this message.
        var answers = new Queue<HttpResponseMessage>([AnswerThatFailsToDispose(403, new HttpRequestException("cleanup"))]);
        var endpoints = new ScriptedEndpoints(_ => answers.TryDequeue(out var next) ? next : ScriptedEndpoints.Answer(503));
        await using var sp = BuildScripted(endpoints, o => o.MaxRetryAttempts = 3);
        var transport = sp.GetRequiredService<IDidCommTransport>();

        var refused = await SendExpectingFailureAsync(transport, Peer);

        endpoints.Posts.Should().ContainSingle("a 403 is final");
        refused.Should().BeOfType<TransportException>().Which.HttpStatusCode.Should().Be(403);
        await SendExpectingFailureAsync(transport, Peer);
        endpoints.Posts.Should().HaveCount(1 + 4, "the breaker did not count the 403 as a failure: one good answer in the window keeps it closed");
    }

    [Fact]
    public async Task An_answer_that_cannot_be_disposed_is_still_judged_by_its_status_503()
    {
        var answers = new Queue<HttpResponseMessage>([AnswerThatFailsToDispose(503, new IOException("cleanup")), ScriptedEndpoints.Answer(202)]);
        var endpoints = new ScriptedEndpoints(_ => answers.TryDequeue(out var next) ? next : AnswerThatFailsToDispose(503, new IOException("cleanup")));
        await using var sp = BuildScripted(endpoints, o => o.MaxRetryAttempts = 3);
        var transport = sp.GetRequiredService<IDidCommTransport>();

        var accepted = await Record.ExceptionAsync(() => SendAsync(transport, Peer));

        accepted.Should().BeNull("a 503 is retried, and the second attempt was accepted");
        endpoints.PostsTo("peer.example").Should().Be(2);
        await SendExpectingFailureAsync(transport, Peer);
        endpoints.PostsTo("peer.example").Should().Be(2 + 4, "the breaker is closed: the 202 is in its window");

        await SendExpectingFailureAsync(transport, Other);
        endpoints.PostsTo("other.example").Should().Be(2, "every 503 counts as a failure, so the second one opens the breaker");
        await SendExpectingFailureAsync(transport, Other);
        endpoints.PostsTo("other.example").Should().Be(2, "the breaker is open");
    }

    [Theory]
    [InlineData(400)]
    [InlineData(404)]
    [InlineData(408)]
    [InlineData(503)]
    [InlineData(599)]
    public void A_failed_answer_is_disposed_and_replaced_by_its_status_and_reason_phrase(int status)
    {
        var content = new DisposalRecorder();
        var answer = new HttpResponseMessage((HttpStatusCode)status) { ReasonPhrase = "Not now", Content = content };
        answer.Headers.Add("X-Large", "value");

        using var kept = HttpDestinationPipelines.StatusOnly(answer);

        content.Disposed.Should().BeTrue();
        kept.Should().NotBeSameAs(answer);
        ((int)kept.StatusCode).Should().Be(status);
        kept.ReasonPhrase.Should().Be("Not now");
        kept.Headers.Should().BeEmpty();
        kept.RequestMessage.Should().BeNull();
    }

    [Theory]
    [InlineData(200)]
    [InlineData(202)]
    [InlineData(307)]
    [InlineData(399)]
    public void Any_other_answer_is_passed_on_untouched(int status)
    {
        var content = new DisposalRecorder();
        using var answer = new HttpResponseMessage((HttpStatusCode)status) { Content = content };

        var kept = HttpDestinationPipelines.StatusOnly(answer);

        kept.Should().BeSameAs(answer);
        content.Disposed.Should().BeFalse();
    }

    [Fact]
    public async Task Many_failed_answers_leave_no_connection_open()
    {
        const int Sends = 20;
        using var closed = new SemaphoreSlim(0);
        await using var server = new StandInProxy(async c =>
        {
            await c.Stream.ReadExactlyAsync(new byte[1], c.Stopping);
            // The rest of this body never comes, so the connection can't be used again: it is closed
            // when the client lets go of the answer, and stays open until then.
            await c.WriteAsync("HTTP/1.1 503 Service Unavailable\r\nContent-Length: 100000000\r\n\r\nx");
            try
            {
                while (await c.Stream.ReadAsync(new byte[1], c.Stopping) > 0)
                {
                }
            }
            catch (IOException)
            {
                // A reset closes the connection too.
            }
            closed.Release();
        });
        // Keeps every answer reachable, so only disposing it can close its connection.
        var answers = new ConcurrentQueue<HttpResponseMessage>();
        await using var sp = Build(
            o =>
            {
                o.CircuitBreakerFailureThreshold = 1000;
                o.OutboundEndpointPolicy = new OutboundEndpointPolicy { AllowedHosts = { "127.0.0.1" } };
            },
            services => services.AddHttpClient(HttpDidCommTransport.HttpClientName).AddHttpMessageHandler(() => new AnswerKeeper(answers)));
        var transport = sp.GetRequiredService<IDidCommTransport>();

        for (var i = 0; i < Sends; i++)
            await SendExpectingFailureAsync(transport, server.Address() + "inbox");

        for (var i = 0; i < Sends; i++)
            (await closed.WaitAsync(HangGuard)).Should().BeTrue("{0} of {1} connections are closed", i, Sends);
        server.Accepted.Should().Be(Sends);
        answers.Should().HaveCount(Sends);
    }

    // ----- the options --------------------------------------------------------------------------

    [Theory]
    [InlineData(nameof(HttpTransportOptions.RequestTimeout))]
    [InlineData(nameof(HttpTransportOptions.CircuitBreakerOpenDuration))]
    [InlineData(nameof(HttpTransportOptions.RetryBaseDelay))]
    public async Task Options_the_pipeline_cannot_be_built_from_fail_when_the_transport_is_created(string option)
    {
        await using var sp = Build(o =>
        {
            o.MaxRetryAttempts = 1;
            typeof(HttpTransportOptions).GetProperty(option)!.SetValue(o, TimeSpan.FromSeconds(-1));
        });

        var thrown = Record.Exception(() => sp.GetRequiredService<IDidCommTransport>());

        thrown.Should().BeOfType<ValidationException>();
    }

    [Fact]
    public async Task Changing_the_options_later_does_not_change_the_pipeline_of_a_new_destination()
    {
        var endpoints = new ScriptedEndpoints(_ => ScriptedEndpoints.Answer(503));
        await using var sp = BuildScripted(endpoints);
        var transport = sp.GetRequiredService<IDidCommTransport>();
        await SendExpectingFailureAsync(transport, Peer);
        var options = sp.GetRequiredService<IOptions<HttpTransportOptions>>().Value;
        options.MaxRetryAttempts = 3;
        options.CircuitBreakerFailureThreshold = 1000;

        for (var i = 0; i < 3; i++)
            await SendExpectingFailureAsync(transport, Other);

        endpoints.PostsTo("other.example").Should().Be(2, "still no retry, and still a breaker that opens after two failures");
    }

    // ----- helpers ------------------------------------------------------------------------------

    /// <summary>A host the URI parser accepts and that has no ASCII form (a lone soft hyphen as a label).</summary>
    private const string UnmappableHost = "\u00ad.example";

    /// <summary>A host name of exactly <paramref name="length"/> characters.</summary>
    private static string HostOfLength(int length) => ".example".PadLeft(length, 'a');

    /// <summary>An address whose path has exactly <paramref name="length"/> characters.</summary>
    private static string AddressWithTarget(int length) => "https://peer.example" + "/".PadRight(length, 'a');

    /// <summary>An address whose path and query together have exactly <paramref name="length"/> characters.</summary>
    private static string AddressWithQuery(int length) => "https://peer.example" + "/inbox?".PadRight(length, 'a');

    private static Uri Destination(int i) => new($"https://peer{i}.example/inbox");

    private static HttpDestinationPipelines NewTable()
    {
        var options = new HttpTransportOptions();
        return new(HttpResiliencePipelineFactory.Create(options), HttpResiliencePipelineFactory.Create(options, circuitBreaker: false)());
    }

    /// <summary>Two failures open a breaker, for longer than any test takes.</summary>
    private static void QuickToOpen(HttpTransportOptions options)
    {
        options.CircuitBreakerFailureThreshold = 2;
        options.CircuitBreakerOpenDuration = TimeSpan.FromMinutes(30);
    }

    private static ServiceProvider BuildScripted(ScriptedEndpoints endpoints, Action<HttpTransportOptions>? configure = null) => Build(
        o =>
        {
            QuickToOpen(o);
            configure?.Invoke(o);
        },
        services => services.AddHttpClient(HttpDidCommTransport.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => endpoints));

    /// <summary>The two failures that open the breaker of <paramref name="endpoint"/> (<see cref="QuickToOpen"/>).</summary>
    private static async Task OpenBreakerAsync(IDidCommTransport transport, string endpoint)
    {
        for (var i = 0; i < 2; i++)
            await SendExpectingFailureAsync(transport, endpoint);
    }

    /// <summary>An answer whose body throws <paramref name="error"/> the first time it is disposed.</summary>
    private static HttpResponseMessage AnswerThatFailsToDispose(int status, Exception error) =>
        new((HttpStatusCode)status) { Content = new StreamContent(new FailsToDispose(error)) };

    private sealed class FailsToDispose(Exception error) : MemoryStream
    {
        private Exception? _error = error;

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (Interlocked.Exchange(ref _error, null) is { } error)
                throw error;
        }
    }

    private sealed class DisposalRecorder() : ByteArrayContent([1])
    {
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class AnswerKeeper(ConcurrentQueue<HttpResponseMessage> answers) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var answer = await base.SendAsync(request, cancellationToken);
            answers.Enqueue(answer);
            return answer;
        }
    }
}
