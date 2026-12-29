using System.Net;
using System.Net.Http;
using AwesomeAssertions;
using DidComm.Exceptions;
using DidComm.Facade;
using DidComm.InteropTests.AspNetCore;
using DidComm.InteropTests.Mediator;
using DidComm.InteropTests.Mediator.Client;
using DidComm.Mediator.Client;
using DidComm.Messages;
using DidComm.Transports;
using DidComm.Transports.Http;
using DidComm.Transports.ReturnRoute;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using static DidComm.InteropTests.Transports.Proxy.HttpTransportHarness;

namespace DidComm.InteropTests.Transports;

/// <summary>
/// A host's logging provider that throws changes nothing about a send (#132): the caller gets the
/// failure the log line is about, and a delivered message stays delivered. The Microsoft logger passes
/// a provider's exception on inside an <see cref="AggregateException"/>, which no loop that catches
/// <see cref="TransportException"/> survives.
/// </summary>
public sealed class ThrowingLogProviderSendTests
{
    // HttpClient.Timeout: before #132 the facade took it for a cancellation and wrote no line about it.
    [Fact]
    public async Task A_send_that_timed_out_is_a_TransportException_when_the_log_line_about_it_throws()
    {
        using var logs = new ThrowingProvider(nameof(DidCommClient), eventId: 4);
        await using var sp = Build(more: services =>
        {
            services.AddLogging(b => b.AddProvider(logs));
            services.AddHttpClient(HttpDidCommTransport.HttpClientName)
                .ConfigureHttpClient(c => c.Timeout = TimeSpan.FromMilliseconds(100))
                .ConfigurePrimaryHttpMessageHandler(() => new Stalled());
        });

        var thrown = await Record.ExceptionAsync(() => sp.GetRequiredService<DidCommClient>()
            .SendPackedAsync("{}"u8.ToArray(), new Uri($"https://{PublicHost}/inbox"), MediaTypes.Encrypted)
            .WaitAsync(HangGuard));

        thrown.Should().BeOfType<TransportException>(Describe(thrown!)).Which.InnerException.Should().BeOfType<TaskCanceledException>();
        logs.Thrown.Should().Be(1, "precondition: the provider threw at the line about the send");
    }

    [Fact]
    public async Task A_loop_that_catches_only_TransportException_outlives_a_timeout_whose_log_line_throws()
    {
        using var logs = new ThrowingProvider(nameof(DidCommClient), eventId: 4);
        var stall = new Stall();
        await using var mediator = await MediatorTestServer.StartAsync();
        await using var harness = await MediatorClientHarness.CreateAsync(mediator, o => o.ConfigureServices = services =>
        {
            services.PostConfigure<HttpTransportOptions>(http => http.MaxRetryAttempts = 0);
            services.AddLogging(b => b.AddProvider(logs));
            // Set for each send, so only the stalled one has little time.
            services.AddHttpClient(HttpDidCommTransport.HttpClientName)
                .ConfigureHttpClient(c => c.Timeout = stall.On ? TimeSpan.FromMilliseconds(100) : MediatorTestServer.Timeout)
                .AddHttpMessageHandler(() => new Stalls(stall));
        });
        var (bob, recipient) = await PickupE2E.EnrolAsync(mediator, harness);
        var alice = await harness.NewAliceAsync();
        var note = await PickupE2E.SendAsync(mediator, alice, recipient);

        stall.On = true;
        var first = await Record.ExceptionAsync(() => harness.Pickup.FetchAsync(mediator.Did, bob.Did, limit: 10));
        stall.On = false;
        var batch = await harness.Pickup.FetchAsync(mediator.Did, bob.Did, limit: 10);

        first.Should().BeOfType<TransportException>(Describe(first!) + ": the loop catches nothing else")
            .Which.InnerException.Should().BeOfType<TaskCanceledException>();
        logs.Thrown.Should().Be(1);
        PickupE2E.ShouldBeAlicesNote(batch.Items.Should().ContainSingle().Subject, alice, recipient, note);
    }

    // The facade's other lines about a send: a pack that fails (2), a returned message that does not
    // unpack (3), and one that is dropped because the addressed DID did not authcrypt it (6).
    [Theory]
    [InlineData(2, "", nameof(SecretNotFoundException))]
    [InlineData(3, "{", nameof(TransportException))]
    [InlineData(6, """{"id":"r-1","typ":"application/didcomm-plain+json","type":"https://didcomm.org/empty/1.0/empty","body":{}}""", null)]
    public async Task No_line_of_the_facade_about_a_send_changes_its_outcome(int eventId, string returned, string? outcome)
    {
        using var logs = new ThrowingProvider(nameof(DidCommClient), eventId);
        await using var host = await ReturnRouteTestHost.StartAsync();
        Func<HttpMessageHandler> stub = () => new Answers(returned);
        await using var client = ReturnRouteClientHarness.Create(host, stub, configureDidComm: b => b.Services.AddLogging(l => l.AddProvider(logs)));
        var options = client.ToServer() with { ReturnRoute = ReturnRouteMode.All };
        if (eventId == 2)
            options = options with { From = host.Carol.Did }; // Alice's container does not hold Carol's keys
        SendResult? result = null;

        var thrown = await Record.ExceptionAsync(async () => result = await client.Client.SendAsync(host.RecordingMessage(host.Alice).Build(), options));

        logs.Thrown.Should().Be(1, "precondition: the provider threw at the line");
        (thrown?.GetType().Name).Should().Be(outcome);
        if (outcome is null)
        {
            thrown.Should().BeNull("the message was delivered");
            result!.Returned.Should().BeNull();
        }
        else if (eventId == 3)
        {
            thrown!.InnerException.Should().BeAssignableTo<DidCommException>("that is why it did not unpack");
        }
    }

    /// <summary>Throws at one event of one category, and is silent otherwise.</summary>
    internal sealed class ThrowingProvider(string category, int eventId) : ILoggerProvider
    {
        private int _thrown;

        public int Thrown => Volatile.Read(ref _thrown);

        public ILogger CreateLogger(string categoryName) => new Line(this, categoryName.EndsWith("." + category, StringComparison.Ordinal));

        public void Dispose()
        {
        }

        private sealed class Line(ThrowingProvider owner, bool ours) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => ours;

            public void Log<TState>(LogLevel logLevel, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (!owner.Matches(id))
                    return;
                Interlocked.Increment(ref owner._thrown);
                throw new IOException("the log disk is full");
            }
        }

        private bool Matches(EventId id) => id.Id == eventId;
    }

    /// <summary>A 200 with this body, as a DIDComm message.</summary>
    private sealed class Answers(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, System.Net.Http.Headers.MediaTypeHeaderValue.Parse(MediaTypes.Encrypted)),
            });
    }

    /// <summary>Never answers; ends when the client gives up.</summary>
    private sealed class Stalled : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }
    }

    private sealed class Stall
    {
        private volatile bool _on;

        public bool On
        {
            get => _on;
            set => _on = value;
        }
    }

    /// <summary>In front of the recipient's network: holds a request back while <paramref name="stall"/> is on.</summary>
    private sealed class Stalls(Stall stall) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (stall.On)
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return await base.SendAsync(request, cancellationToken);
        }
    }
}
