using System.Net;
using System.Net.Http;
using AwesomeAssertions;
using DidComm.Consistency;
using DidComm.Exceptions;
using DidComm.InteropTests.AspNetCore;
using DidComm.Messages;
using DidComm.Protocols.TrustPing;
using DidComm.Transports;
using DidComm.Transports.Http;
using DidComm.Transports.ReturnRoute;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using static DidComm.InteropTests.Transports.Proxy.HttpTransportHarness;

namespace DidComm.InteropTests.Transports;

/// <summary>
/// A returned body that is not complete within <see cref="HttpTransportOptions.RequestTimeout"/> is
/// discarded, and one whose sender gave up is a cancellation, also when the stream says nothing about it
/// (FR-RR-07, #132): it may report the end of the wait as the end of the body, or hand over the last
/// bytes too late. A stream that throws at the deadline is covered by <c>HttpTransportResponseTests</c>.
/// </summary>
public sealed class HttpTransportReadDeadlineTests
{
    private const string Endpoint = "https://agents.example/inbox";
    private const int Chunked = 65_537; // one byte more than the transport reads into a buffer of the declared size

    /// <summary>The declared length, how many bytes come in time, and whether the rest comes late or never.</summary>
    public static TheoryData<int?, int, bool> LateBodies => new()
    {
        { null, 0, false },
        { null, 10, false },           // the whole body, but its end is late
        { null, 4, true },
        { 10, 4, false },
        { 10, 4, true },
        { Chunked, 65_000, false },
        { Chunked, 65_000, true },
    };

    [Theory]
    [MemberData(nameof(LateBodies))]
    public async Task A_body_that_is_not_complete_in_time_is_discarded_when_the_stream_ends_quietly(int? declared, int inTime, bool restIsLate)
    {
        var logs = new HttpTransportResponseTests.ListLogger();
        await using var sp = BuildOver(() => new LateStream(BodyOf(declared), inTime, restIsLate), declared, TimeSpan.FromMilliseconds(250), logs);

        var result = await sp.GetRequiredService<IDidCommTransport>().SendAsync(Request(), CancellationToken.None).WaitAsync(HangGuard);

        result.Should().BeEquivalentTo(new { Accepted = true, HttpStatusCode = (int?)200, ResponseDiscarded = true });
        result.ResponsePayload.Should().BeNull();
        logs.Warnings.Should().ContainSingle().Which.Should().Contain("ReadTimeout");
    }

    [Theory]
    [MemberData(nameof(LateBodies))]
    public async Task A_body_whose_sender_gave_up_is_a_cancellation_when_the_stream_ends_quietly(int? declared, int inTime, bool restIsLate)
    {
        using var caller = new CancellationTokenSource();
        var logs = new HttpTransportResponseTests.ListLogger();
        await using var sp = BuildOver(() => new LateStream(BodyOf(declared), inTime, restIsLate, caller), declared, HangGuard, logs);

        var thrown = await Record.ExceptionAsync(() => sp.GetRequiredService<IDidCommTransport>().SendAsync(Request(), caller.Token).WaitAsync(HangGuard));

        thrown.Should().BeAssignableTo<OperationCanceledException>(thrown is null ? "nothing was thrown" : Describe(thrown))
            .Which.CancellationToken.Should().Be(caller.Token);
        logs.Warnings.Should().BeEmpty("a cancelled send is not a discarded response");
    }

    // The control: the same streams, when nothing makes them wait.
    [Theory]
    [InlineData(null)]
    [InlineData(10)]
    [InlineData(Chunked)]
    public async Task The_same_body_in_time_is_returned_in_full(int? declared)
    {
        var logs = new HttpTransportResponseTests.ListLogger();
        await using var sp = BuildOver(() => new LateStream(BodyOf(declared), int.MaxValue, false), declared, HangGuard, logs);

        var result = await sp.GetRequiredService<IDidCommTransport>().SendAsync(Request(), CancellationToken.None).WaitAsync(HangGuard);

        result.ResponsePayload!.Value.ToArray().Should().Equal(BodyOf(declared));
        logs.Warnings.Should().BeEmpty();
    }

    // At the facade, with the server's own valid reply: it would unpack, and it is too late.
    [Theory]
    [InlineData(false, false)] // no length: the whole reply in time, its end late
    [InlineData(true, false)]  // a declared length: the last byte late
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task At_the_facade_a_reply_that_is_not_complete_in_time_is_a_failed_send_with_status_200(bool declared, bool callerCancels)
    {
        using var caller = new CancellationTokenSource();
        await using var host = await ReturnRouteTestHost.StartAsync();
        var late = false;
        await using var client = ReturnRouteClientHarness.Create(
            host,
            () => new LateReplies(host.Server.CreateHandler(), body => late
                ? new LateStream(body, declared ? body.Length - 1 : body.Length, restIsLate: declared, callerCancels ? caller : null)
                : new LateStream(body, int.MaxValue, false), declared),
            o => o.RequestTimeout = callerCancels ? HangGuard : TimeSpan.FromSeconds(3)); // also the server's time to answer
        (await PingAsync()).Returned!.Message.Type.Should().Be(TrustPing.ResponseType, "precondition: the reply is valid when it is in time");
        late = true;

        SendResult? result = null;
        var thrown = await Record.ExceptionAsync(async () => result = await PingAsync());

        result.Should().BeNull("no reply is handed over");
        if (callerCancels)
            thrown.Should().BeAssignableTo<OperationCanceledException>(Describe(thrown!));
        else
            thrown.Should().BeOfType<TransportException>(Describe(thrown!)).Which.HttpStatusCode.Should().Be(200);

        Task<SendResult> PingAsync() => client.Client.SendAsync(
            new MessageBuilder().WithType(TrustPing.PingType).WithFrom(host.Alice.Did).WithTo(host.ServerDid).Build(),
            client.ToServer() with { ReturnRoute = ReturnRouteMode.All },
            caller.Token).WaitAsync(HangGuard);
    }

    // ----- the harness -----------------------------------------------------------------------------

    private static byte[] BodyOf(int? declared) => Enumerable.Range(0, declared ?? 10).Select(i => (byte)i).ToArray();

    private static ServiceProvider BuildOver(Func<Stream> body, int? declared, TimeSpan timeout, HttpTransportResponseTests.ListLogger logs) =>
        Build(o => o.RequestTimeout = timeout, s =>
        {
            s.AddHttpClient(HttpDidCommTransport.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new Stub(() => Returned(body(), declared)));
            s.AddSingleton<ILogger<HttpDidCommTransport>>(logs);
        });

    private static TransportRequest Request() =>
        new(new Uri(Endpoint), new byte[] { 0x7b, 0x7d }, MediaTypes.Encrypted) { MaxResponseBytes = 2 * Chunked };

    private static HttpResponseMessage Returned(Stream body, int? declared)
    {
        var content = new StreamContent(body);
        content.Headers.TryAddWithoutValidation("Content-Type", MediaTypes.Encrypted).Should().BeTrue();
        content.Headers.ContentLength = declared;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private sealed class Stub(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(answer());
    }

    /// <summary>The server's answers, each body replaced by a stream over the same bytes.</summary>
    private sealed class LateReplies(HttpMessageHandler server, Func<byte[], Stream> body, bool declared) : DelegatingHandler(server)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var answer = await base.SendAsync(request, cancellationToken);
            var bytes = await answer.Content.ReadAsByteArrayAsync(cancellationToken);
            return Returned(body(bytes), declared ? bytes.Length : null);
        }
    }

    /// <summary>
    /// Gives the first <paramref name="inTime"/> bytes at once. When more is asked for it waits until its
    /// read is cancelled, and says nothing about that: it gives the rest (<paramref name="restIsLate"/>)
    /// or reports the end. With <paramref name="caller"/>, the wait is ended by the caller.
    /// </summary>
    private sealed class LateStream(byte[] body, int inTime, bool restIsLate, CancellationTokenSource? caller = null) : MemoryStream
    {
        private int _position;

        // Not seekable: without a declared length the content has none, and the transport reads to the end.
        public override bool CanSeek => false;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var available = Math.Min(inTime, body.Length) - _position;
            if (available == 0 && inTime <= body.Length)
            {
                caller?.Cancel();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
                available = restIsLate ? body.Length - _position : 0;
            }
            var n = Math.Min(available, buffer.Length);
            body.AsMemory(_position, n).CopyTo(buffer);
            _position += n;
            return n;
        }
    }
}
