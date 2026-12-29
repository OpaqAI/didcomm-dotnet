using System.Net;
using System.Net.Http;
using AwesomeAssertions;
using DidComm.Exceptions;
using DidComm.InteropTests.AspNetCore;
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
/// Once the endpoint has answered, that answer is the outcome of the send (#132). The content of a
/// response can be the host's own, so what it throws while it is disposed, or while it says how long it
/// is, must not replace the answer, the refusal the answer stands for, or the caller's cancellation.
/// </summary>
public sealed class HttpTransportAnswerStandsTests
{
    private const string Endpoint = "https://agents.example/inbox";
    private static readonly byte[] Body = "{\"a\":1}"u8.ToArray();

    // ----- a response that cannot be disposed ------------------------------------------------------

    public static TheoryData<string> CleanupFaults => new() { nameof(IOException), nameof(TransportException), nameof(OperationCanceledException) };

    [Theory]
    [MemberData(nameof(CleanupFaults))]
    public async Task A_2xx_is_accepted_when_disposing_the_response_throws(string fault)
    {
        var content = new BadCleanup(fault);
        await using var sp = BuildOver(_ => new HttpResponseMessage(HttpStatusCode.Accepted) { Content = content });

        var result = await SendAsync(sp.GetRequiredService<IDidCommTransport>(), Endpoint);

        result.Should().BeEquivalentTo(new { Accepted = true, HttpStatusCode = (int?)202 });
        content.Disposals.Should().Be(1, "precondition: the cleanup ran and threw");
    }

    [Theory]
    [MemberData(nameof(CleanupFaults))]
    public async Task A_refusal_keeps_the_endpoints_status_when_disposing_the_response_throws(string fault)
    {
        var content = new BadCleanup(fault);
        await using var sp = BuildOver(_ => new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = content });

        var thrown = await SendExpectingFailureAsync(sp.GetRequiredService<IDidCommTransport>(), Endpoint);

        thrown.Should().BeOfType<TransportException>(Describe(thrown)).Which.HttpStatusCode.Should().Be(403);
        content.Disposals.Should().Be(1);
    }

    // The same for an answer that is not the last one: the next hop, or the next attempt, still runs.
    [Theory]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task A_send_goes_on_after_an_answer_whose_disposal_throws(HttpStatusCode first)
    {
        var content = new BadCleanup(nameof(IOException));
        var posts = 0;
        await using var sp = BuildOver(_ =>
        {
            if (++posts > 1)
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            var answer = new HttpResponseMessage(first) { Content = content };
            answer.Headers.Location = first == HttpStatusCode.TemporaryRedirect ? new Uri(Endpoint + "/next") : null;
            return answer;
        }, configure: o => o.MaxRetryAttempts = 1);

        var result = await SendAsync(sp.GetRequiredService<IDidCommTransport>(), Endpoint);

        result.Accepted.Should().BeTrue();
        posts.Should().Be(2);
        content.Disposals.Should().Be(1);
    }

    // The body is read in full (or found too long, or cancelled) before anything is cleaned up.
    [Theory]
    [InlineData("read")]
    [InlineData("over the cap")]
    [InlineData("cancelled")]
    public async Task A_returned_body_is_what_was_read_of_it_when_closing_the_stream_throws(string outcome)
    {
        using var caller = new CancellationTokenSource();
        var logs = new HttpTransportResponseTests.ListLogger();
        await using var sp = BuildOver(_ => Returned(new BadStream(outcome == "cancelled" ? caller : null)), logs);
        var request = Request(maxResponseBytes: outcome == "over the cap" ? Body.Length - 1 : 1024);

        TransportResult? result = null;
        var thrown = await Record.ExceptionAsync(async () => result = await sp.GetRequiredService<IDidCommTransport>().SendAsync(request, caller.Token));

        if (outcome == "cancelled")
        {
            thrown.Should().BeAssignableTo<OperationCanceledException>(Describe(thrown!));
            return;
        }
        thrown.Should().BeNull();
        result!.ResponseDiscarded.Should().Be(outcome == "over the cap");
        if (outcome == "read")
            result.ResponsePayload!.Value.ToArray().Should().Equal(Body);
        logs.Warnings.Should().HaveCount(outcome == "over the cap" ? 1 : 0, "a discard is logged once, and a body that was read is none");
    }

    // ----- a content that cannot say how long it is ------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_length_that_cannot_be_read_is_an_unreadable_body_or_the_callers_cancellation(bool callerCancels)
    {
        using var caller = new CancellationTokenSource();
        var logs = new HttpTransportResponseTests.ListLogger();
        await using var sp = BuildOver(_ => Returned(new BadLength(callerCancels ? caller : null)), logs);

        TransportResult? result = null;
        var thrown = await Record.ExceptionAsync(async () => result = await sp.GetRequiredService<IDidCommTransport>().SendAsync(Request(maxResponseBytes: 1024), caller.Token));

        if (callerCancels)
        {
            thrown.Should().BeAssignableTo<OperationCanceledException>(Describe(thrown!)).Which.CancellationToken.Should().Be(caller.Token);
            logs.Warnings.Should().BeEmpty();
            return;
        }
        thrown.Should().BeNull();
        result!.Should().BeEquivalentTo(new { Accepted = true, HttpStatusCode = (int?)200, ResponseDiscarded = true });
        logs.Warnings.Should().ContainSingle().Which.Should().Contain("ReadFailed (IOException;");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task At_the_facade_a_length_that_cannot_be_read_is_a_TransportException_with_status_200_or_the_callers_cancellation(bool callerCancels)
    {
        using var caller = new CancellationTokenSource();
        await using var host = await ReturnRouteTestHost.StartAsync();
        Func<HttpMessageHandler> stub = () => new Stub(_ => Returned(new BadLength(callerCancels ? caller : null)));
        await using var client = ReturnRouteClientHarness.Create(host, stub);

        var thrown = await Record.ExceptionAsync(() => client.Client.SendAsync(
            host.RecordingMessage(host.Alice).Build(), client.ToServer() with { ReturnRoute = ReturnRouteMode.All }, caller.Token));

        if (callerCancels)
            thrown.Should().BeAssignableTo<OperationCanceledException>(Describe(thrown!));
        else
            thrown.Should().BeOfType<TransportException>(Describe(thrown!)).Which.HttpStatusCode.Should().Be(200);
    }

    // ----- the harness -----------------------------------------------------------------------------

    private static ServiceProvider BuildOver(
        Func<HttpRequestMessage, HttpResponseMessage> respond,
        HttpTransportResponseTests.ListLogger? logs = null,
        Action<HttpTransportOptions>? configure = null) =>
        Build(configure, s =>
        {
            s.AddHttpClient(HttpDidCommTransport.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new Stub(respond));
            if (logs is not null)
                s.AddSingleton<ILogger<HttpDidCommTransport>>(logs);
        });

    private static TransportRequest Request(int maxResponseBytes) =>
        new(new Uri(Endpoint), new byte[] { 0x7b, 0x7d }, MediaTypes.Encrypted) { MaxResponseBytes = maxResponseBytes };

    /// <summary>A 200 with a DIDComm body and no declared length.</summary>
    private static HttpResponseMessage Returned(Stream body)
    {
        var content = new StreamContent(body);
        content.Headers.TryAddWithoutValidation("Content-Type", MediaTypes.Encrypted).Should().BeTrue();
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }

    /// <summary>An empty content whose disposal throws.</summary>
    internal sealed class BadCleanup(string fault) : HttpContent
    {
        private int _disposals;

        public int Disposals => Volatile.Read(ref _disposals);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => Task.CompletedTask;

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return true;
        }

        protected override void Dispose(bool disposing)
        {
            Interlocked.Increment(ref _disposals);
            throw fault switch
            {
                nameof(TransportException) => new TransportException("cleanup", 401, "https"),
                nameof(OperationCanceledException) => new OperationCanceledException("cleanup"),
                _ => new IOException("cleanup"),
            };
        }
    }

    /// <summary>A body that reads well, or cancels <paramref name="cancels"/> on the first read, and throws when it is closed.</summary>
    private sealed class BadStream(CancellationTokenSource? cancels) : MemoryStream(Body)
    {
        // Not seekable: no length, so the transport reads to the end.
        public override bool CanSeek => false;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancels?.Cancel();
            return cancellationToken.IsCancellationRequested
                ? ValueTask.FromCanceled<int>(cancellationToken)
                : base.ReadAsync(buffer, cancellationToken);
        }

        protected override void Dispose(bool disposing) => throw new IOException("cleanup");
    }

    /// <summary>A body whose length cannot be read; asking for it cancels <paramref name="cancels"/> first.</summary>
    private sealed class BadLength(CancellationTokenSource? cancels) : MemoryStream(Body)
    {
        public override long Length
        {
            get
            {
                cancels?.Cancel();
                throw new IOException("the length is gone");
            }
        }
    }
}
