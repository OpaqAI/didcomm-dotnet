using System.Net;
using System.Net.Http;
using AwesomeAssertions;
using DidComm.Exceptions;
using DidComm.Mediator.Client;
using DidComm.Transports.Http;
using Microsoft.Extensions.DependencyInjection;
using Polly.CircuitBreaker;
using Xunit;

namespace DidComm.InteropTests.Mediator.Client;

/// <summary>
/// A host's polling loop lives through a mediator outage, and through a fault of one send (#132). The loop catches the one exception the
/// library documents for a failed send, <see cref="TransportException"/>. While the mediator is down
/// the HTTP transport's circuit breaker opens, and the loop has to see that as the same type: an
/// exception of any other type ends the loop, and the recipient gets no more messages.
/// </summary>
public sealed class PickupClientOpenBreakerTests
{
    [Fact]
    public async Task A_loop_that_catches_only_TransportException_outlives_an_open_breaker_and_fetches_the_waiting_message()
    {
        var outage = new Outage();
        await using var mediator = await MediatorTestServer.StartAsync();
        await using var harness = await MediatorClientHarness.CreateAsync(mediator, o => o.ConfigureServices = services =>
        {
            services.PostConfigure<HttpTransportOptions>(http =>
            {
                http.MaxRetryAttempts = 0;
                http.CircuitBreakerFailureThreshold = 2;
                http.CircuitBreakerOpenDuration = TimeSpan.FromMilliseconds(500); // the shortest Polly accepts
            });
            services.AddHttpClient(HttpDidCommTransport.HttpClientName).AddHttpMessageHandler(() => new OutageHandler(outage));
        });
        var (bob, recipient) = await PickupE2E.EnrolAsync(mediator, harness);
        var alice = await harness.NewAliceAsync();
        var note = await PickupE2E.SendAsync(mediator, alice, recipient);
        var failures = new List<TransportException>();
        PickupBatch? batch = null;
        using var hangGuard = new CancellationTokenSource(MediatorTestServer.Timeout);

        outage.On = true;
        var ended = await Record.ExceptionAsync(PollUntilAMessageArrivesAsync);

        ended.Should().BeNull("the loop catches TransportException, and nothing else may end it");
        failures.Should().Contain(f => f.HttpStatusCode == 503, "the mediator was down");
        failures.Should().Contain(f => f.InnerException is BrokenCircuitException, "the breaker opened while the loop was running");
        PickupE2E.ShouldBeAlicesNote(batch!.Items.Should().ContainSingle().Subject, alice, recipient, note);

        // The host's loop. The mediator comes back only once the loop has seen the breaker open, so the
        // test never depends on how many polls that takes.
        async Task PollUntilAMessageArrivesAsync()
        {
            while (batch is not { Items.Count: > 0 })
            {
                try
                {
                    batch = await harness.Pickup.FetchAsync(mediator.Did, bob.Did, limit: 10, ct: hangGuard.Token);
                }
                catch (TransportException ex)
                {
                    failures.Add(ex);
                    if (ex.InnerException is BrokenCircuitException)
                        outage.On = false;
                    await Task.Delay(TimeSpan.FromMilliseconds(20), hangGuard.Token);
                }
            }
        }
    }

    // One send meets a disposed object of the host's, in a handler, while the container is alive. The
    // fault passes; the loop must be there for the next fetch.
    [Fact]
    public async Task A_loop_that_catches_only_TransportException_outlives_a_disposed_object_under_one_send()
    {
        var fault = new OneFault();
        await using var mediator = await MediatorTestServer.StartAsync();
        await using var harness = await MediatorClientHarness.CreateAsync(mediator, o => o.ConfigureServices = services =>
        {
            services.PostConfigure<HttpTransportOptions>(http => http.MaxRetryAttempts = 0);
            services.AddHttpClient(HttpDidCommTransport.HttpClientName).AddHttpMessageHandler(() => new DisposedBufferHandler(fault));
        });
        var (bob, recipient) = await PickupE2E.EnrolAsync(mediator, harness);
        var alice = await harness.NewAliceAsync();
        var note = await PickupE2E.SendAsync(mediator, alice, recipient);

        fault.Arm();
        var first = await Record.ExceptionAsync(() => harness.Pickup.FetchAsync(mediator.Did, bob.Did, limit: 10));
        var batch = await harness.Pickup.FetchAsync(mediator.Did, bob.Did, limit: 10);

        first.Should().BeOfType<TransportException>("the loop catches nothing else")
            .Which.InnerException.Should().BeOfType<ObjectDisposedException>();
        PickupE2E.ShouldBeAlicesNote(batch.Items.Should().ContainSingle().Subject, alice, recipient, note);
    }

    private sealed class OneFault
    {
        private int _armed;

        public void Arm() => Volatile.Write(ref _armed, 1);

        public bool Take() => Interlocked.Exchange(ref _armed, 0) == 1;
    }

    /// <summary>Reads a buffer it has already disposed, once.</summary>
    private sealed class DisposedBufferHandler(OneFault fault) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (fault.Take())
            {
                var buffer = new MemoryStream(new byte[1]);
                buffer.Dispose();
                buffer.ReadByte();
            }
            return base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class Outage
    {
        private volatile bool _on;

        /// <summary>Whether the mediator answers 503 to everything.</summary>
        public bool On
        {
            get => _on;
            set => _on = value;
        }
    }

    /// <summary>In front of the recipient's network: answers 503 itself during the outage.</summary>
    private sealed class OutageHandler(Outage outage) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => outage.On
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))
                : base.SendAsync(request, cancellationToken);
    }
}
