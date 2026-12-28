using AwesomeAssertions;
using DidComm.AspNetCore;
using DidComm.InteropTests.Mediator;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DidComm.InteropTests.AspNetCore;

/// <summary>
/// #98 FX-1 (PR #130 review P1, PR #151 review 1): the decisions of
/// <see cref="HttpResponseAcknowledgement"/> under a deadline, on a <see cref="DefaultHttpContext"/>
/// whose start and abort the test controls, with the deadline on a hand-moved clock. The endpoint-level
/// behaviour is in <c>MediatorAcknowledgementDeadlineTests</c> (TestServer),
/// <c>MediatorAcknowledgementDeadlineKestrelTests</c> and
/// <c>MediatorAcknowledgementMiddlewareKestrelTests</c> (Kestrel); these pin the orders those cannot
/// produce on demand.
/// </summary>
public sealed class HttpResponseAcknowledgementTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private static readonly IServiceProvider Services = new ServiceCollection().AddLogging().BuildServiceProvider();

    // ---- the deadline ---------------------------------------------------------------------------

    [Theory]
    [InlineData(TaskStatus.RanToCompletion)]
    [InlineData(TaskStatus.Faulted)]
    [InlineData(TaskStatus.Canceled)]
    public void A_write_that_ended_is_left_alone_by_the_deadline_even_before_its_continuation_decided(TaskStatus end)
    {
        var (acknowledgement, request, time) = NewForward();
        request.Start();
        // The server is done with the response, but the result's continuation has not run yet.
        acknowledgement.Writing(end switch
        {
            TaskStatus.RanToCompletion => Task.CompletedTask,
            TaskStatus.Faulted => Task.FromException(new IOException("reset")),
            _ => Task.FromCanceled(new CancellationToken(canceled: true)),
        });

        time.Advance(Deadline);

        request.Aborts.Should().Be(0, "a response the server is done with is never aborted");
        acknowledgement.Acknowledged.IsCompleted.Should().BeFalse("the result decides");
        if (end is TaskStatus.RanToCompletion)
            acknowledgement.HandedOver();
        else
            acknowledgement.Failed();
        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.RanToCompletion);
        time.ScheduledTimers.Should().Be(0);
    }

    [Theory]
    [InlineData(false, TaskStatus.Canceled)]
    [InlineData(true, TaskStatus.RanToCompletion)]
    public void A_forwards_202_still_pending_at_the_deadline_is_aborted_and_acknowledged_only_if_it_had_started(bool started, TaskStatus expected)
    {
        var (acknowledgement, request, time) = NewForward();
        if (started)
            request.Start();
        var pending = new TaskCompletionSource();
        acknowledgement.Writing(pending.Task);

        time.Advance(Deadline - TimeSpan.FromTicks(1));
        var abortsBefore = request.Aborts;
        var decidedBefore = acknowledgement.Acknowledged.IsCompleted;
        time.Advance(TimeSpan.FromTicks(1));
        var atTheDeadline = acknowledgement.Acknowledged.Status;
        request.Start(); // a server that marks an aborted response as started all the same
        pending.SetResult();
        acknowledgement.HandedOver();

        abortsBefore.Should().Be(0);
        decidedBefore.Should().BeFalse();
        request.Aborts.Should().Be(1);
        atTheDeadline.Should().Be(expected);
        acknowledgement.Acknowledged.Status.Should().Be(expected, "the deadline decided first");
        time.ScheduledTimers.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_202_that_the_deadlines_abort_did_not_stop_is_acknowledged(bool serverRefuses)
    {
        var (acknowledgement, request, time) = NewForward();
        request.OnAbort = serverRefuses ? () => throw new InvalidOperationException("refused") : request.Start;

        time.Advance(Deadline);

        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.RanToCompletion, "the sender may have the 202, or still get it");
        request.Aborts.Should().Be(1);
    }

    [Fact]
    public void A_returned_200_still_pending_at_the_deadline_is_aborted_and_not_acknowledged()
    {
        var (acknowledgement, request, time) = NewUnderDeadline(acceptsForward: false);
        request.Start();
        acknowledgement.Writing(new TaskCompletionSource().Task);

        time.Advance(Deadline);

        request.Aborts.Should().Be(1);
        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.Canceled);
        time.ScheduledTimers.Should().Be(0);
    }

    [Fact]
    public void Once_handed_over_neither_the_deadline_nor_a_later_abort_takes_the_acknowledgement_back()
    {
        var (acknowledgement, request, time) = NewForward();
        request.Start();
        acknowledgement.Writing(Task.CompletedTask);

        acknowledgement.HandedOver();
        var timersAfterHandingOver = time.ScheduledTimers;
        request.HangUp(); // the client closes its connection while later completion callbacks run
        time.Advance(Deadline * 2);

        timersAfterHandingOver.Should().Be(0, "handing over disposes the deadline");
        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.RanToCompletion);
        request.Aborts.Should().Be(0);
    }

    // ---- a request cancelled before its 202 started ---------------------------------------------

    [Fact]
    public void A_cancelled_request_whose_202_has_not_started_is_aborted_and_a_late_hand_over_changes_nothing()
    {
        var (acknowledgement, request, time) = NewForward();

        request.HangUp();
        var statusAtTheHangUp = acknowledgement.Acknowledged.Status;
        request.Start(); // Kestrel marks the response of a closed connection as started, and writes nothing
        acknowledgement.Writing(Task.CompletedTask);
        acknowledgement.HandedOver();
        time.Advance(Deadline);

        statusAtTheHangUp.Should().Be(TaskStatus.Canceled);
        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.Canceled);
        request.Aborts.Should().Be(1, "the cancelled token does not say that the connection is closed, so the 202 is withdrawn, once");
        time.ScheduledTimers.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_202_that_the_abort_did_not_stop_is_left_to_the_write(bool serverRefuses)
    {
        var (acknowledgement, request, time) = NewForward();
        // It starts during the abort, or the server refuses the abort: either way it can still go out.
        request.OnAbort = serverRefuses ? () => throw new InvalidOperationException("refused") : request.Start;

        request.TimeOut();
        var decidedAtTheTimeout = acknowledgement.Acknowledged.IsCompleted;
        acknowledgement.HandedOver();

        decidedAtTheTimeout.Should().BeFalse();
        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.RanToCompletion);
        time.ScheduledTimers.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_request_cancelled_while_the_handler_ran_is_never_answered_202(bool serverRefuses)
    {
        var (context, request) = NewContext();
        var time = new QaManualTimeProvider();
        var acknowledgement = HttpResponseAcknowledgement.Start(context);
        request.TimeOut();
        var abortsWhileTheHandlerRan = request.Aborts;
        if (serverRefuses)
            request.OnAbort = () => throw new InvalidOperationException("refused");

        await Under(acknowledgement, time, acceptsForward: true).ExecuteAsync(context);

        abortsWhileTheHandlerRan.Should().Be(0, "the host may still answer the request it gave up on (504)");
        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.Canceled);
        request.Aborts.Should().Be(1);
        context.Response.HasStarted.Should().BeFalse();
        if (serverRefuses)
            context.Response.StatusCode.Should().Be(StatusCodes.Status500InternalServerError, "the server still answers");
        time.ScheduledTimers.Should().Be(0);
    }

    // ---- a request cancelled after its 202 started ----------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_request_cancelled_after_its_202_started_is_acknowledged_when_the_write_ends(bool writeFails)
    {
        var (acknowledgement, request, time) = NewForward();
        request.Start();
        acknowledgement.Writing(new TaskCompletionSource().Task);

        request.HangUp();
        var decidedAtTheHangUp = acknowledgement.Acknowledged.IsCompleted;
        var timersAtTheHangUp = time.ScheduledTimers;
        if (writeFails)
            acknowledgement.Failed();
        else
            acknowledgement.HandedOver();

        decidedAtTheHangUp.Should().BeFalse("the sender may have read its 202 before it hung up");
        timersAtTheHangUp.Should().Be(1, "the deadline still bounds the write");
        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.RanToCompletion);
        request.Aborts.Should().Be(0);
        time.ScheduledTimers.Should().Be(0);
    }

    [Fact]
    public void The_deadline_still_decides_a_write_that_never_ends_after_the_request_was_cancelled()
    {
        var (acknowledgement, request, time) = NewForward();
        request.Start();
        request.TimeOut();

        time.Advance(Deadline);

        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.RanToCompletion, "a reservation is never held past the deadline");
        request.Aborts.Should().Be(1);
        time.ScheduledTimers.Should().Be(0);
    }

    // ---- the result -----------------------------------------------------------------------------

    public enum End { Finished, Faulted, Throws }

    [Theory]
    [InlineData(End.Finished)]
    [InlineData(End.Faulted)]
    [InlineData(End.Throws)]
    public async Task The_result_acknowledges_a_202_that_started_however_CompleteAsync_ends_after_a_hang_up(End end)
    {
        var (context, request) = NewContext();
        request.Completing = () =>
        {
            request.HangUp();
            return EndOf(end);
        };
        var time = new QaManualTimeProvider();
        var acknowledgement = HttpResponseAcknowledgement.Start(context);

        await Under(acknowledgement, time, acceptsForward: true).ExecuteAsync(context); // a failed write of a cancelled request is its end, not an error

        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.RanToCompletion);
        request.Aborts.Should().Be(0);
        time.ScheduledTimers.Should().Be(0);
    }

    [Theory]
    [InlineData(End.Faulted)]
    [InlineData(End.Throws)]
    public async Task The_result_rethrows_a_failure_of_a_live_request_and_acknowledges_the_202_that_started(End end)
    {
        var (context, request) = NewContext();
        request.Completing = () => EndOf(end);
        var time = new QaManualTimeProvider();
        var acknowledgement = HttpResponseAcknowledgement.Start(context);

        var act = () => Under(acknowledgement, time, acceptsForward: true).ExecuteAsync(context);

        await act.Should().ThrowAsync<IOException>();
        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.RanToCompletion);
        time.ScheduledTimers.Should().Be(0);
    }

    [Fact]
    public async Task A_202_that_failed_to_start_is_withdrawn_and_the_failure_rethrown()
    {
        var (context, request) = NewContext();
        request.Starting = () => throw new IOException("a wrapper's own failure");
        request.CancelsOnAbort = false; // as Kestrel: not inside the abort
        var time = new QaManualTimeProvider();
        var acknowledgement = HttpResponseAcknowledgement.Start(context);

        var act = () => Under(acknowledgement, time, acceptsForward: true).ExecuteAsync(context);

        await act.Should().ThrowAsync<IOException>();
        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.Canceled);
        request.Aborts.Should().Be(1, "middleware that handles the exception must not answer 2xx for a dropped forward");
        time.ScheduledTimers.Should().Be(0);
    }

    /// <summary>
    /// The request is cancelled on another thread while the handler returns: either that thread finds the
    /// 202 and withdraws it, or the result finds the acknowledgement cancelled. Many rounds, because the
    /// gap that was here is a few instructions wide.
    /// </summary>
    [Fact]
    public void A_cancellation_that_races_the_handlers_return_never_leaves_a_sent_202_unacknowledged()
    {
        const int rounds = 100_000;
        var time = new QaManualTimeProvider();
        FakeRequest request = null!;
        using var step = new Barrier(2);
        var canceller = new Thread(() =>
        {
            for (var i = 0; i < rounds; i++)
            {
                step.SignalAndWait();
                Thread.SpinWait(i % 23);
                request.TimeOut();
                step.SignalAndWait();
            }
        }) { IsBackground = true };
        canceller.Start();
        var sentAndDropped = 0;
        for (var i = 0; i < rounds; i++)
        {
            (var context, request) = NewContext();
            var acknowledgement = HttpResponseAcknowledgement.Start(context);
            step.SignalAndWait();
            Thread.SpinWait(i % 7);
            // Nothing in it waits, so it has ended when the call returns.
            Under(acknowledgement, time, acceptsForward: true).ExecuteAsync(context).IsCompletedSuccessfully.Should().BeTrue();
            step.SignalAndWait();
            if (acknowledgement.Acknowledged.IsCanceled && request.StartedWithoutAnAbort)
                sentAndDropped++;
        }
        canceller.Join();

        sentAndDropped.Should().Be(0);
    }

    [Fact]
    public async Task A_start_that_fails_because_the_deadline_aborted_it_is_the_end_of_the_request_not_an_error()
    {
        var (context, request) = NewContext();
        request.CancelsOnAbort = false; // Kestrel cancels RequestAborted a moment after the abort
        var time = new QaManualTimeProvider();
        request.Starting = () =>
        {
            time.Advance(Deadline);
            throw new IOException("aborted");
        };
        var acknowledgement = HttpResponseAcknowledgement.Start(context);

        await Under(acknowledgement, time, acceptsForward: true).ExecuteAsync(context);

        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.Canceled);
        request.Aborts.Should().Be(1);
    }

    [Fact]
    public async Task A_write_that_the_deadlines_own_abort_ends_is_the_end_of_the_request_not_an_error()
    {
        var (context, request) = NewContext();
        request.CancelsOnAbort = false; // as Kestrel: a moment later, so the token does not explain the failure yet
        var write = new TaskCompletionSource(); // a plain one: the result goes on inside the abort
        request.Completing = () => write.Task;
        request.OnAbort = () => write.SetException(new IOException("aborted"));
        var time = new QaManualTimeProvider();
        var acknowledgement = HttpResponseAcknowledgement.Start(context);
        var result = Under(acknowledgement, time, acceptsForward: true).ExecuteAsync(context);

        // Off the test's synchronization context, as a timer callback is: only there does the result go on inline.
        await Task.Run(() => time.Advance(Deadline));
        await result;

        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.RanToCompletion, "the 202 had started");
        request.Aborts.Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_request_that_times_out_as_its_response_starts_withdraws_a_forwards_202_but_not_a_returned_200(bool acceptsForward)
    {
        var (context, request) = NewContext();
        request.Starting = request.TimeOut;
        var time = new QaManualTimeProvider();
        var acknowledgement = HttpResponseAcknowledgement.Start(context);

        await Under(acknowledgement, time, acceptsForward).ExecuteAsync(context);

        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.Canceled, "the request was cancelled before its response started");
        request.Aborts.Should().Be(acceptsForward ? 1 : 0, "nothing waits on a returned 200, and what it carries stays queued");
        request.Completions.Should().Be(1, "an aborted response is completed into nothing");
        time.ScheduledTimers.Should().Be(0);
    }

    // ---- helpers --------------------------------------------------------------------------------

    private static Task EndOf(End end) => end switch
    {
        End.Finished => Task.CompletedTask,
        End.Faulted => Task.FromException(new IOException("reset")),
        _ => throw new IOException("reset"),
    };

    private static IResult Under(HttpResponseAcknowledgement acknowledgement, TimeProvider time, bool acceptsForward)
        => acknowledgement.WithDeadline(
            acceptsForward ? Results.StatusCode(StatusCodes.Status202Accepted) : Results.Bytes("delivery"u8.ToArray()),
            time, Deadline, new ResponseDeadlineLog(), logger: null, acceptsForward);

    private static (HttpResponseAcknowledgement Acknowledgement, FakeRequest Request, QaManualTimeProvider Time) NewForward() => NewUnderDeadline(acceptsForward: true);

    private static (HttpResponseAcknowledgement Acknowledgement, FakeRequest Request, QaManualTimeProvider Time) NewUnderDeadline(bool acceptsForward)
    {
        var (context, request) = NewContext();
        var time = new QaManualTimeProvider();
        var acknowledgement = HttpResponseAcknowledgement.Start(context);
        Under(acknowledgement, time, acceptsForward);
        return (acknowledgement, request, time);
    }

    private static (DefaultHttpContext Context, FakeRequest Request) NewContext()
    {
        var request = new FakeRequest();
        var context = new DefaultHttpContext { RequestServices = Services };
        context.Features.Set<IHttpRequestLifetimeFeature>(request);
        context.Features.Set<IHttpResponseFeature>(new FakeResponse(request));
        context.Features.Set<IHttpResponseBodyFeature>(new FakeBody(request));
        return (context, request);
    }

    /// <summary>
    /// The server's side of one request: whether its response has started, and an abort that cancels
    /// <c>RequestAborted</c> at once (as the test server does) and is counted.
    /// </summary>
    private sealed class FakeRequest : IHttpRequestLifetimeFeature
    {
        private readonly CancellationTokenSource _aborted = new();
        private readonly object _output = new();
        private volatile bool _started;
        private volatile int _aborts;

        public CancellationToken RequestAborted
        {
            get => _aborted.Token;
            set => throw new NotSupportedException();
        }

        public bool Started => _started;

        /// <summary>The response started, and nothing had aborted the request by then: it reached the client.</summary>
        public bool StartedWithoutAnAbort { get; private set; }

        /// <summary>How often the acknowledgement aborted the request.</summary>
        public int Aborts => _aborts;

        public int Completions { get; set; }

        /// <summary>Runs as the response starts, before it is marked as started (<c>OnStarting</c>).</summary>
        public Action Starting { get; set; } = static () => { };

        public Func<Task> Completing { get; set; } = static () => Task.CompletedTask;

        /// <summary>Runs inside an abort.</summary>
        public Action OnAbort { get; set; } = static () => { };

        public bool CancelsOnAbort { get; set; } = true;

        /// <summary>As Kestrel: marked as started first, then written, unless the request was aborted.</summary>
        public void Start()
        {
            _started = true;
            lock (_output)
                StartedWithoutAnAbort = _aborts == 0;
        }

        /// <summary>The client closes its connection.</summary>
        public void HangUp() => _aborted.Cancel();

        /// <summary>Cancel <c>RequestAborted</c> with the connection left open, as a request timeout does.</summary>
        public void TimeOut() => _aborted.Cancel();

        public void Abort()
        {
            lock (_output)
                _aborts++;
            OnAbort();
            if (CancelsOnAbort)
                _aborted.Cancel();
        }
    }

    private sealed class FakeResponse(FakeRequest request) : HttpResponseFeature
    {
        public override bool HasStarted => request.Started;
    }

    private sealed class FakeBody(FakeRequest request) : StreamResponseBodyFeature(new StartingStream(request))
    {
        public override async Task StartAsync(CancellationToken cancellationToken = default)
        {
            StartingStream.Start(request);
            await base.StartAsync(cancellationToken);
        }

        public override Task CompleteAsync()
        {
            request.Completions++;
            return request.Completing();
        }
    }

    /// <summary>
    /// A body whose first byte starts the response, as a server's does. It ignores the token of a write:
    /// ASP.NET Core itself aborts a request whose body write was cancelled, and only the aborts of the
    /// class under test are to be counted.
    /// </summary>
    private sealed class StartingStream(FakeRequest request) : MemoryStream
    {
        public static void Start(FakeRequest request)
        {
            if (request.Started)
                return;
            request.Starting();
            request.Start();
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Start(request);
            return base.WriteAsync(buffer, CancellationToken.None);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Start(request);
            return base.WriteAsync(buffer, offset, count, CancellationToken.None);
        }
    }
}
