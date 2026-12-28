using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http;
using AwesomeAssertions;
using DidComm.Facade;
using DidComm.InteropTests.Mediator;
using DidComm.InteropTests.Mediator.Client;
using DidComm.Mediator.Client;
using DidComm.Mediator.Coordination;
using DidComm.Messages;
using DidComm.Samples.Shared;
using DidComm.Transports;
using DidComm.Transports.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;
using static DidComm.InteropTests.Transports.Proxy.HttpTransportHarness;

namespace DidComm.InteropTests.Transports;

/// <summary>
/// QA of FR-TRN-08's breaker per destination (#131), from the side of a user of the library: a wallet
/// between a dead peer and its mediator, a breaker's life from opening to recovery while the host is
/// busy with other destinations, what counts as a failure, chains of redirects, and that nothing is
/// shared between transports. <see cref="HttpTransportBreakerPerDestinationTests"/> has the key, the
/// table and its bounds.
/// </summary>
/// <remarks>
/// The tests read attempts made and destinations reached, not the type of a failed send's exception.
/// </remarks>
public sealed class HttpTransportBreakerQaTests
{
    private const string Peer = "https://peer.example/inbox";
    private const string Other = "https://other.example/inbox";

    // ----- the issue, with the library's own clients --------------------------------------------

    [Fact]
    public async Task A_wallet_whose_peer_is_dead_still_enrols_and_picks_up_at_its_mediator()
    {
        const string DeadHost = "inbox.test"; // A known test host that no server answers for.
        var attempts = new ConcurrentQueue<string>();
        await using var mediator = await MediatorTestServer.StartAsync();
        await using var wallet = await MediatorClientHarness.CreateAsync(mediator, o =>
        {
            o.ConfigureServices = services => services.AddHttpClient(HttpDidCommTransport.HttpClientName)
                .AddHttpMessageHandler(() => new HostRecorder(attempts));
            // The harness turns retries and the breaker off. These are the defaults, on a clock that
            // no slow machine can run out.
            o.DidComm = b => b.Services.Configure<HttpTransportOptions>(h =>
            {
                h.MaxRetryAttempts = 3;
                h.RetryBaseDelay = TimeSpan.FromMilliseconds(1);
                h.CircuitBreakerFailureThreshold = 5;
                h.CircuitBreakerOpenDuration = TimeSpan.FromMinutes(30);
            });
        });
        var bob = await wallet.NewPeerAsync();
        var deadPeer = mediator.Own(await MediatorCast.MintPeerAsync(new DidCommServiceSpec($"http://{DeadHost}/", Accept: ["didcomm/v2"])));
        var alice = await wallet.NewAliceAsync();

        // Enough failed attempts to open a breaker, before the mediator was ever asked anything.
        (await WriteToDeadPeerAsync()).Should().NotBeNull();
        (await WriteToDeadPeerAsync()).Should().NotBeNull();
        attempts.Should().HaveCount(5).And.OnlyContain(host => host == DeadHost);

        var grant = await wallet.Mediation.RequestMediationAsync(mediator.Did, bob.Did);
        var recipient = await PickupE2E.NewRecipientForAsync(mediator, wallet, grant!);
        await wallet.Mediation.UpdateRecipientsAsync(mediator.Did, bob.Did, [new RecipientUpdate(recipient.Did, RecipientUpdateAction.Add)]);
        (await WriteToDeadPeerAsync()).Should().NotBeNull();
        var note = await PickupE2E.SendAsync(mediator, alice, recipient);
        var batch = await wallet.Pickup.FetchAsync(mediator.Did, bob.Did, limit: 10);
        (await WriteToDeadPeerAsync()).Should().NotBeNull();

        PickupE2E.ShouldBeAlicesNote(batch.Items.Should().ContainSingle().Subject, alice, recipient, note);
        (await mediator.StatusAsync(bob)).MessageCount.Should().Be(0, "the wallet's acknowledgement reached the mediator too");
        attempts.Count(host => host == DeadHost).Should().Be(5, "the mediator's answers do not close the dead peer's breaker");

        Task<Exception?> WriteToDeadPeerAsync() => Record.ExceptionAsync(() => wallet.Client.SendAsync(
            new MessageBuilder().WithType("https://didcomm.org/basicmessage/2.0/message").WithFrom(bob.Did).WithTo(deadPeer.Did).Build(),
            new SendOptions([deadPeer.Did], bob.Did)).WaitAsync(HangGuard));
    }

    // ----- a breaker's life on a busy host ------------------------------------------------------

    [Theory]
    [InlineData(3, 5, new[] { 4, 1, 0, 0 })] // The defaults: it opens after the first attempt of the second send.
    [InlineData(0, 5, new[] { 1, 1, 1, 1, 1, 0 })]
    [InlineData(3, 3, new[] { 3, 0 })] // One send can open it, and then ends one retry early.
    [InlineData(0, 1, new[] { 1, 1, 0 })] // Values below 2 count as 2.
    public async Task Successes_elsewhere_do_not_delay_the_opening_and_an_opening_ends_the_retries(int retries, int threshold, int[] attemptsPerSend)
    {
        var peer = new Uri(Peer);
        var endpoints = new ScriptedEndpoints(request => ScriptedEndpoints.Answer(request.RequestUri == peer ? 503 : 202));
        await using var sp = BuildScripted(endpoints, o =>
        {
            o.MaxRetryAttempts = retries;
            o.CircuitBreakerFailureThreshold = threshold;
        });
        var transport = sp.GetRequiredService<IDidCommTransport>();
        var made = new List<int>();

        foreach (var _ in attemptsPerSend)
        {
            await SendAsync(transport, Other);
            var before = endpoints.PostsTo(peer.Host);
            await SendExpectingFailureAsync(transport, Peer);
            made.Add(endpoints.PostsTo(peer.Host) - before);
        }

        made.Should().Equal(attemptsPerSend);
        endpoints.PostsTo("other.example").Should().Be(attemptsPerSend.Length);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task An_open_breaker_lets_one_attempt_through_per_open_duration_and_closes_when_one_succeeds(int retries)
    {
        const int Threshold = 3;
        var open = TimeSpan.FromMilliseconds(500); // Also the window, and the shortest one Polly takes.
        var peer = new Uri(Peer);
        var status = 503;
        var clock = Stopwatch.StartNew();
        var attempts = new ConcurrentQueue<TimeSpan>();
        var endpoints = new ScriptedEndpoints(request =>
        {
            if (request.RequestUri != peer)
                return ScriptedEndpoints.Answer(202);
            attempts.Enqueue(clock.Elapsed);
            return ScriptedEndpoints.Answer(Volatile.Read(ref status));
        });
        await using var sp = BuildScripted(endpoints, o =>
        {
            o.MaxRetryAttempts = retries;
            o.RetryBaseDelay = TimeSpan.FromMilliseconds(1);
            o.CircuitBreakerFailureThreshold = Threshold;
            o.CircuitBreakerOpenDuration = open;
        });
        var transport = sp.GetRequiredService<IDidCommTransport>();

        // Every wait below sends until the product did what is waited for. Only a machine on which every
        // send for half a minute takes longer than the open duration could not see the breaker open.
        await SendUntilAsync(reachesThePeer: false, atOnce: Threshold);
        var opening = attempts.Count;
        await SendUntilAsync(reachesThePeer: true);
        await SendUntilAsync(reachesThePeer: true);
        var whileFailing = attempts.Skip(opening).ToArray();
        Volatile.Write(ref status, 202);
        await SendUntilAsync(reachesThePeer: true);
        var recovered = attempts.Count;
        Volatile.Write(ref status, 503);
        for (var i = 0; i < Threshold; i++)
            await SendExpectingFailureAsync(transport, Peer);

        whileFailing.Length.Should().BeGreaterThanOrEqualTo(2);
        foreach (var (failed, next) in whileFailing.Zip(whileFailing.Skip(1)))
            (next - failed).Should().BeGreaterThan(open * 0.8, "a failed attempt keeps the breaker open for the same time again"); // Polly reads another clock.
        (attempts.Count - recovered).Should().BeGreaterThanOrEqualTo(Threshold, "the success closed the breaker, which counts from zero again");

        async Task SendUntilAsync(bool reachesThePeer, int atOnce = 0)
        {
            var waited = Stopwatch.StartNew();
            while (true)
            {
                (await SendAsync(transport, Other)).Accepted.Should().BeTrue("no state of the peer's breaker stops another destination");
                // Together, so that they fail within one window however slow the machine is.
                await Task.WhenAll(Enumerable.Range(0, atOnce).Select(_ => Record.ExceptionAsync(() => SendAsync(transport, Peer))));
                var before = attempts.Count;
                await Record.ExceptionAsync(() => SendAsync(transport, Peer));
                if (attempts.Count > before == reachesThePeer)
                    return;
                waited.Elapsed.Should().BeLessThan(HangGuard);
                await Task.Delay(5);
            }
        }
    }

    // ----- what counts as a failure -------------------------------------------------------------

    [Theory]
    [InlineData("no answer in time", true)]
    [InlineData("408", true)]
    [InlineData("404", false)]
    public async Task A_timeout_and_a_408_open_the_breaker_and_a_404_does_not(string failure, bool opens)
    {
        var endpoints = new ScriptedEndpoints(async (_, ct) =>
        {
            if (failure == "no answer in time")
                await Task.Delay(Timeout.InfiniteTimeSpan, ct); // Until the transport gives this attempt up.
            return ScriptedEndpoints.Answer(int.Parse(failure));
        });
        await using var sp = BuildScripted(endpoints, o =>
        {
            if (failure == "no answer in time")
                o.RequestTimeout = TimeSpan.FromMilliseconds(100);
        });
        var transport = sp.GetRequiredService<IDidCommTransport>();

        for (var i = 0; i < 6; i++)
            await SendExpectingFailureAsync(transport, Peer);

        // On a slow machine an attempt can time out before it gets as far as the endpoint, hence "at most".
        if (opens)
            endpoints.Posts.Count.Should().BeLessThanOrEqualTo(2, "two failures opened the breaker");
        else
            endpoints.Posts.Should().HaveCount(6, "the server answered every time, so it is not down");
    }

    // ----- chains of redirects ------------------------------------------------------------------

    [Fact]
    public async Task Each_server_of_a_redirect_chain_has_its_own_breaker_also_for_a_relative_Location()
    {
        var endpoints = new ScriptedEndpoints(request => request.RequestUri!.AbsoluteUri switch
        {
            "https://one.example/start" => ScriptedEndpoints.Answer(307, "https://two.example/a/b"),
            "https://two.example/a/b" => ScriptedEndpoints.Answer(307, "c?d=e"),
            "https://two.example/a/c?d=e" => ScriptedEndpoints.Answer(307, "https://three.example/end"),
            "https://three.example/end" => ScriptedEndpoints.Answer(503),
            _ => ScriptedEndpoints.Answer(202),
        });
        await using var sp = BuildScripted(endpoints);
        var transport = sp.GetRequiredService<IDidCommTransport>();

        for (var i = 0; i < 3; i++)
            await SendExpectingFailureAsync(transport, "https://one.example/start");

        string[] redirects = ["https://one.example/start", "https://two.example/a/b", "https://two.example/a/c?d=e"];
        endpoints.Posts.Select(p => p.Uri.AbsoluteUri).Should().Equal(
            [.. redirects, "https://three.example/end", .. redirects, "https://three.example/end", .. redirects],
            "only the last server failed, so the third send stops before it and nowhere earlier");
        foreach (var redirecting in new[] { "https://one.example/inbox", "https://two.example/inbox" })
            (await SendAsync(transport, redirecting)).Accepted.Should().BeTrue();
    }

    // ----- nothing is shared between transports -------------------------------------------------

    [Fact]
    public async Task Two_transports_share_no_breaker_even_over_one_client_factory()
    {
        var endpoints = new ScriptedEndpoints(_ => ScriptedEndpoints.Answer(503));
        await using var sp = BuildScripted(endpoints);
        var one = sp.GetRequiredService<IDidCommTransport>();
        var two = new HttpDidCommTransport(sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<IOptions<HttpTransportOptions>>());
        for (var i = 0; i < 3; i++)
            await SendExpectingFailureAsync(one, Peer);
        endpoints.Posts.Should().HaveCount(2, "precondition: the first transport's breaker is open");

        await SendExpectingFailureAsync(two, Peer);

        endpoints.Posts.Should().HaveCount(3, "the second transport has not failed at this destination yet");
    }

    [Fact]
    public async Task The_hosts_open_breaker_for_a_server_does_not_stop_the_mediators_push_to_it()
    {
        const string Inbox = "https://203.0.113.10/inbox";
        var endpoints = new ScriptedEndpoints(request => ScriptedEndpoints.Answer(request.RequestUri!.AbsoluteUri == Inbox ? 202 : 503));
        await using var host = DirectPushHost.Build(
            http: o =>
            {
                QuickToOpen(o);
                o.MaxRetryAttempts = 0;
            },
            primary: endpoints);
        var transport = host.Services.GetRequiredService<IDidCommTransport>();
        for (var i = 0; i < 3; i++)
            await SendExpectingFailureAsync(transport, "https://203.0.113.10/failing");
        endpoints.Posts.Should().HaveCount(2, "precondition: the host's breaker for the server is open");

        var delivered = await host.PushAsync(Inbox);

        delivered.Should().BeTrue();
        endpoints.Posts.Should().HaveCount(3);
    }

    // ----- helpers ------------------------------------------------------------------------------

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

    private sealed class HostRecorder(ConcurrentQueue<string> hosts) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            hosts.Enqueue(request.RequestUri!.Host);
            return base.SendAsync(request, cancellationToken);
        }
    }
}
