using AwesomeAssertions;
using DidComm.AspNetCore;
using DidComm.InteropTests.Mediator;
using DidComm.InteropTests.Transports;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DidComm.InteropTests.AspNetCore;

/// <summary>
/// #98 FX-1 (PR #130 review P1, PR #151 reviews 1 and 2): the decisions of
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

    /// <summary>On some servers the abort runs the host's <c>RequestAborted</c> callbacks, and one of them may not return.</summary>
    [Fact]
    public void A_202_that_had_started_is_acknowledged_without_waiting_for_the_deadlines_abort()
    {
        var (acknowledgement, request, time) = NewForward();
        request.Start();
        acknowledgement.Writing(new TaskCompletionSource().Task);
        var duringTheAbort = TaskStatus.Created;
        request.OnAbort = () => duringTheAbort = acknowledgement.Acknowledged.Status;

        time.Advance(Deadline);

        duringTheAbort.Should().Be(TaskStatus.RanToCompletion);
        request.Aborts.Should().Be(1);
    }

    [Fact]
    public async Task An_abort_the_server_refused_is_not_logged_and_a_later_failure_is_still_the_hosts_to_see()
    {
        var (context, request) = NewContext();
        var write = new TaskCompletionSource();
        request.Completing = () => write.Task;
        request.OnAbort = () => throw new InvalidOperationException("refused");
        var time = new QaManualTimeProvider();
        var logs = new CapturingLoggerProvider();
        var acknowledgement = HttpResponseAcknowledgement.Start(context);
        var result = acknowledgement.WithDeadline(Results.StatusCode(StatusCodes.Status202Accepted), time, Deadline,
            new ResponseDeadlineLog(), logs.CreateLogger("deadline"), acceptsForward: true).ExecuteAsync(context);

        time.Advance(Deadline);
        write.SetException(new IOException("reset"));
        var failure = await Record.ExceptionAsync(() => result);

        request.Aborts.Should().Be(1);
        failure.Should().BeOfType<IOException>("nothing aborted the request");
        logs.Entries.Should().BeEmpty("the line says that the request was aborted");
        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.RanToCompletion);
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

    /// <summary>A cancelled request does not mean that the client is gone (a request timeout), so its 200 can still be stuck.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_returned_200_keeps_its_deadline_when_its_request_is_cancelled(bool whileTheHandlerRan)
    {
        var (context, request) = NewContext();
        var time = new QaManualTimeProvider();
        var acknowledgement = HttpResponseAcknowledgement.Start(context);
        if (whileTheHandlerRan)
            request.TimeOut();
        Under(acknowledgement, time, acceptsForward: false);
        if (!whileTheHandlerRan)
            request.TimeOut();

        time.Advance(Deadline - TimeSpan.FromTicks(1));
        var abortsBefore = request.Aborts;
        time.Advance(TimeSpan.FromTicks(1));

        abortsBefore.Should().Be(0, "a returned 200 is not withdrawn");
        request.Aborts.Should().Be(1);
        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.Canceled);
        time.ScheduledTimers.Should().Be(0);
    }

    /// <summary>What the host answers in its place is the host's own response, which the lease does not bound.</summary>
    [Fact]
    public async Task The_deadline_of_a_returned_200_ends_when_its_start_fails()
    {
        var (context, request) = NewContext();
        request.Starting = () => throw new IOException("a callback of other middleware");
        var time = new QaManualTimeProvider();
        var acknowledgement = HttpResponseAcknowledgement.Start(context);

        var failure = await Record.ExceptionAsync(() => Under(acknowledgement, time, acceptsForward: false).ExecuteAsync(context));
        time.Advance(Deadline);

        failure.Should().BeOfType<IOException>();
        time.ScheduledTimers.Should().Be(0);
        request.Aborts.Should().Be(0);
        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.Canceled);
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
    public void A_202_that_the_abort_of_a_cancelled_request_did_not_stop_is_acknowledged(bool serverRefuses)
    {
        var (acknowledgement, request, time) = NewForward();
        // It starts during the abort, or the server refuses the abort: either way it can still go out.
        request.OnAbort = serverRefuses ? () => throw new InvalidOperationException("refused") : request.Start;

        request.TimeOut();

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

    [Fact]
    public void A_forward_dropped_while_the_handler_ran_has_its_request_aborted_even_if_the_endpoints_result_never_runs()
    {
        var (context, request) = NewContext();
        var time = new QaManualTimeProvider();
        var acknowledgement = HttpResponseAcknowledgement.Start(context);
        request.TimeOut();

        Under(acknowledgement, time, acceptsForward: true); // a host's endpoint filter answers with another result

        request.Aborts.Should().Be(1, "whatever is answered instead must not tell the sender that its message was taken");
        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.Canceled);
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

    // ---- a response that other middleware keeps back --------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_response_completed_before_the_server_started_it_is_not_handed_over_and_keeps_its_deadline(bool acceptsForward)
    {
        var (acknowledgement, request, time) = NewUnderDeadline(acceptsForward);
        acknowledgement.Writing(Task.CompletedTask); // a wrapper's own completion
        acknowledgement.HandedOver();
        var decidedAtTheHandOver = acknowledgement.Acknowledged.IsCompleted;
        var timersAtTheHandOver = time.ScheduledTimers;

        time.Advance(Deadline);

        decidedAtTheHandOver.Should().BeFalse("the server has nothing of it yet");
        timersAtTheHandOver.Should().Be(1);
        request.Aborts.Should().Be(1);
        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.Canceled);
        time.ScheduledTimers.Should().Be(0);
    }

    [Fact]
    public void The_deadline_does_not_leave_a_response_that_was_kept_back_to_a_result_that_will_not_decide()
    {
        var (acknowledgement, request, time) = NewForward();
        acknowledgement.Writing(Task.CompletedTask); // a wrapper's own completion, before its continuation ran

        time.Advance(Deadline);
        acknowledgement.HandedOver();

        request.Aborts.Should().Be(1);
        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.Canceled);
    }

    [Theory]
    [InlineData(StatusCodes.Status202Accepted, TaskStatus.RanToCompletion)]
    [InlineData(StatusCodes.Status504GatewayTimeout, TaskStatus.Canceled)]
    public void A_response_sent_on_later_that_is_stuck_at_the_deadline_is_aborted_and_acknowledged_only_if_it_is_a_2xx(int status, TaskStatus expected)
    {
        var (acknowledgement, request, time) = NewForward();
        acknowledgement.Writing(Task.CompletedTask);
        acknowledgement.HandedOver();
        request.Response.StatusCode = status;
        request.Start(); // the middleware answers, to a client that does not read

        time.Advance(Deadline);

        request.Aborts.Should().Be(1, "the wrapper's completion does not count as the server's");
        acknowledgement.Acknowledged.Status.Should().Be(expected);
    }

    [Theory]
    [InlineData(StatusCodes.Status202Accepted, true, TaskStatus.RanToCompletion)]
    [InlineData(StatusCodes.Status200OK, true, TaskStatus.RanToCompletion)]
    [InlineData(StatusCodes.Status302Found, true, TaskStatus.Canceled)]
    [InlineData(StatusCodes.Status504GatewayTimeout, true, TaskStatus.Canceled)]
    [InlineData(StatusCodes.Status504GatewayTimeout, false, TaskStatus.RanToCompletion)] // nothing waits on a returned 200
    public async Task What_the_sender_was_answered_in_the_end_decides_a_response_that_was_kept_back(int status, bool acceptsForward, TaskStatus expected)
    {
        var (acknowledgement, request, time) = NewUnderDeadline(acceptsForward);
        acknowledgement.Writing(Task.CompletedTask);
        acknowledgement.HandedOver();

        request.Response.StatusCode = status;
        request.Start();
        await request.EndAsync();

        acknowledgement.Acknowledged.Status.Should().Be(expected);
        request.Aborts.Should().Be(0);
        time.ScheduledTimers.Should().Be(0);
    }

    [Fact]
    public async Task A_202_that_a_callback_turned_into_an_error_as_it_started_is_not_acknowledged()
    {
        var (context, request) = NewContext();
        request.Starting = () => context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        var acknowledgement = HttpResponseAcknowledgement.Start(context);

        await Under(acknowledgement, new QaManualTimeProvider(), acceptsForward: true).ExecuteAsync(context);

        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.Canceled, "its sender was told to send again");
        request.Aborts.Should().Be(0, "that answer may go out");
    }

    // ---- two threads ----------------------------------------------------------------------------

    /// <summary>
    /// The deadline and a cancelled request (a host's request timeout) come together, and the server runs
    /// the rest of the request inside the abort. Whoever comes second must return while the first is still
    /// aborting: a cancelled token's cleanup, which may be part of that rest, waits for its callbacks. On
    /// threads of their own, so that a deadlock fails this test instead of hanging it.
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void A_deadline_and_a_cancellation_that_overlap_do_not_wait_for_each_other(bool deadlineFirst, bool writeFails)
    {
        var bound = TimeSpan.FromSeconds(5);
        var (acknowledgement, request, time) = NewForward();
        acknowledgement.Writing(new TaskCompletionSource().Task);
        void PassTheDeadline() => time.Advance(Deadline);
        var second = new Thread(deadlineFirst ? request.TimeOut : PassTheDeadline) { IsBackground = true };
        var secondReturned = false;
        request.CancelsOnAbort = false; // the second thread does that here
        request.OnAbort = () =>
        {
            request.Start();
            second.Start();
            secondReturned = second.Join(bound);
            if (writeFails)
                acknowledgement.Failed();
            else
                acknowledgement.HandedOver();
        };
        var first = new Thread(deadlineFirst ? PassTheDeadline : request.TimeOut) { IsBackground = true };

        first.Start();
        var firstReturned = first.Join(bound * 2);

        secondReturned.Should().BeTrue("it finds the decision taken");
        firstReturned.Should().BeTrue();
        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.RanToCompletion, "the 202 started");
        request.Aborts.Should().Be(1);
        time.ScheduledTimers.Should().Be(0);
    }

    /// <summary>
    /// The write ends inside the abort of a cancelled request, whose callback is still running: ending the
    /// request must not wait for that callback.
    /// </summary>
    [Fact]
    public void A_request_that_ends_on_another_thread_during_its_abort_does_not_wait_for_the_cancellations_callback()
    {
        var bound = TimeSpan.FromSeconds(5);
        var (acknowledgement, request, _) = NewForward();
        var ended = false;
        request.CancelsOnAbort = false;
        request.OnAbort = () =>
        {
            request.Start();
            var end = new Thread(acknowledgement.HandedOver) { IsBackground = true };
            end.Start();
            ended = end.Join(bound);
        };
        var cancellation = new Thread(request.TimeOut) { IsBackground = true };

        cancellation.Start();
        var returned = cancellation.Join(bound * 2);

        ended.Should().BeTrue();
        returned.Should().BeTrue();
        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.RanToCompletion);
    }

    /// <summary>
    /// A returned 200 whose dispatch used up its time is due at once, and a host's clock may run a timer
    /// that is due inside <c>CreateTimer</c>: the abort is then made inside <c>WithDeadline</c>, and must not
    /// hold a cancelled request there either.
    /// </summary>
    [Fact]
    public void A_deadline_that_fires_while_it_is_being_set_does_not_hold_up_a_cancellation()
    {
        var bound = TimeSpan.FromSeconds(5);
        var (context, request) = NewContext();
        var acknowledgement = HttpResponseAcknowledgement.Start(context);
        var cancellationReturned = false;
        request.CancelsOnAbort = false;
        request.OnAbort = () =>
        {
            var cancellation = new Thread(request.TimeOut) { IsBackground = true };
            cancellation.Start();
            cancellationReturned = cancellation.Join(bound);
        };
        var time = new DueInsideCreateTimer();

        acknowledgement.WithDeadline(Results.Bytes("delivery"u8.ToArray()), time, TimeSpan.Zero, new ResponseDeadlineLog(), logger: null, acceptsForward: false);

        cancellationReturned.Should().BeTrue();
        request.Aborts.Should().Be(1);
        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.Canceled);
        time.Disposed.Should().BeTrue("a timer that fired before it was kept is not left behind");
    }

    private sealed class DueInsideCreateTimer : TimeProvider, ITimer
    {
        public bool Disposed { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            callback(state);
            return this;
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) => !Disposed;

        public void Dispose() => Disposed = true;

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// A server uses its request objects again once the completion callbacks have ended (Kestrel: for the
    /// connection's next request). An abort that is still running must not reach that one.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_server_is_kept_from_using_the_request_again_until_its_abort_is_decided(bool deadline)
    {
        var (acknowledgement, request, time) = NewForward();
        Task? end = null;
        var endedDuringTheAbort = true;
        request.OnAbort = () =>
        {
            end = request.EndAsync();
            endedDuringTheAbort = end.IsCompleted;
        };

        if (deadline)
            time.Advance(Deadline);
        else
            request.TimeOut();

        endedDuringTheAbort.Should().BeFalse();
        await end!.WaitAsync(TimeSpan.FromSeconds(5));
        acknowledgement.Acknowledged.IsCompleted.Should().BeTrue();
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

    // ---- a server that cannot abort a request -----------------------------------------------------
    //
    // PR #151 review 3. The server has no lifetime feature, so HttpContext supplies ASP.NET Core's default
    // one, whose Abort() does nothing: the sender is answered whatever was cancelled.

    /// <summary>When the request is cancelled.</summary>
    public enum Cancelled
    {
        Never,
        WhileTheHandlerRan,
        AfterTheResultWasMade,
    }

    public static TheoryData<Cancelled, int, TaskStatus> AnswersWithoutAnAbort()
    {
        var data = new TheoryData<Cancelled, int, TaskStatus>();
        foreach (var cancelled in Enum.GetValues<Cancelled>())
        {
            data.Add(cancelled, StatusCodes.Status202Accepted, TaskStatus.RanToCompletion);
            data.Add(cancelled, StatusCodes.Status200OK, TaskStatus.RanToCompletion);
            data.Add(cancelled, StatusCodes.Status504GatewayTimeout, TaskStatus.Canceled);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(AnswersWithoutAnAbort))]
    public async Task Without_an_abort_only_what_the_sender_was_answered_decides(Cancelled cancelled, int status, TaskStatus expected)
    {
        var (context, server, timeout) = NewContextWithoutAnAbort();
        var time = new QaManualTimeProvider();
        var acknowledgement = HttpResponseAcknowledgement.Start(context);
        if (cancelled is Cancelled.WhileTheHandlerRan)
            timeout.Cancel();
        var result = Under(acknowledgement, time, acceptsForward: true);
        if (cancelled is Cancelled.AfterTheResultWasMade)
            timeout.Cancel();
        await result.ExecuteAsync(context);
        var statusOfTheResult = context.Response.StatusCode;
        var startedByTheResult = context.Response.HasStarted;
        var decidedByTheResult = acknowledgement.Acknowledged.IsCompleted;
        var timers = time.ScheduledTimers;

        context.Response.StatusCode = status; // other middleware, or a host's endpoint filter
        server.Start();
        await server.EndAsync();

        statusOfTheResult.Should().Be(StatusCodes.Status202Accepted);
        startedByTheResult.Should().BeFalse("the server starts it, once nothing can fail any more");
        decidedByTheResult.Should().BeFalse("nothing was withdrawn, and nothing was sent");
        timers.Should().Be(1, "the forward does not wait past the deadline");
        acknowledgement.Acknowledged.Status.Should().Be(expected);
        time.ScheduledTimers.Should().Be(0);
    }

    /// <summary>
    /// AWS Lambda's server does not report a streamed response as started. An exception handler or a request
    /// timeout then sets an error although the 202 is with the sender.
    /// </summary>
    [Theory]
    [InlineData(StatusCodes.Status202Accepted, StatusCodes.Status500InternalServerError, TaskStatus.RanToCompletion)]
    [InlineData(StatusCodes.Status504GatewayTimeout, StatusCodes.Status202Accepted, TaskStatus.Canceled)]
    public async Task Without_an_abort_a_status_set_after_the_response_was_sent_does_not_count(int sent, int setLater, TaskStatus expected)
    {
        var (context, server, _) = NewContextWithoutAnAbort();
        server.ReportsAStart = false;
        var time = new QaManualTimeProvider();
        var acknowledgement = HttpResponseAcknowledgement.Start(context);
        Under(acknowledgement, time, acceptsForward: true);
        context.Response.StatusCode = sent;
        server.Start();

        context.Response.StatusCode = setLater;
        await server.EndAsync();

        context.Response.HasStarted.Should().BeFalse("precondition");
        acknowledgement.Acknowledged.Status.Should().Be(expected);
        time.ScheduledTimers.Should().Be(0);
    }

    /// <summary>
    /// The pipeline threw before the response started: AWS Lambda's server then sends an error of its own for a
    /// streamed response, and leaves the status as it was.
    /// </summary>
    [Fact]
    public async Task Without_an_abort_a_202_that_never_started_is_not_acknowledged()
    {
        var (context, server, _) = NewContextWithoutAnAbort();
        var time = new QaManualTimeProvider();
        var acknowledgement = HttpResponseAcknowledgement.Start(context);
        await Under(acknowledgement, time, acceptsForward: true).ExecuteAsync(context);

        await server.EndAsync();

        context.Response.StatusCode.Should().Be(StatusCodes.Status202Accepted, "precondition");
        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.Canceled);
        time.ScheduledTimers.Should().Be(0);
    }

    /// <summary>What was sent, if anything, when the deadline passes. Until something is, a 202 can still go out.</summary>
    [Theory]
    [InlineData(StatusCodes.Status202Accepted, false, TaskStatus.RanToCompletion)]
    [InlineData(StatusCodes.Status504GatewayTimeout, false, TaskStatus.RanToCompletion)]
    [InlineData(StatusCodes.Status202Accepted, true, TaskStatus.RanToCompletion)]
    [InlineData(StatusCodes.Status504GatewayTimeout, true, TaskStatus.Canceled)]
    public void Without_an_abort_a_forward_still_waiting_at_the_deadline_is_acknowledged_unless_an_error_was_sent(int status, bool sent, TaskStatus expected)
    {
        var (context, server, _) = NewContextWithoutAnAbort();
        var time = new QaManualTimeProvider();
        var logs = new CapturingLoggerProvider();
        var acknowledgement = HttpResponseAcknowledgement.Start(context);
        acknowledgement.WithDeadline(Results.StatusCode(StatusCodes.Status202Accepted), time, Deadline,
            new ResponseDeadlineLog(), logs.CreateLogger("deadline"), acceptsForward: true);
        context.Response.StatusCode = status;
        if (sent)
            server.Start();

        time.Advance(Deadline - TimeSpan.FromTicks(1));
        var decidedBefore = acknowledgement.Acknowledged.IsCompleted;
        time.Advance(TimeSpan.FromTicks(1));

        decidedBefore.Should().BeFalse();
        acknowledgement.Acknowledged.Status.Should().Be(expected);
        logs.Entries.Should().BeEmpty("the line says that the request was aborted");
        time.ScheduledTimers.Should().Be(0);
    }

    /// <summary>The acknowledgement of any other handler: its response has no deadline.</summary>
    [Theory]
    [InlineData(StatusCodes.Status202Accepted, false, TaskStatus.RanToCompletion)]
    [InlineData(StatusCodes.Status504GatewayTimeout, false, TaskStatus.Canceled)]
    [InlineData(StatusCodes.Status202Accepted, true, TaskStatus.Canceled)]
    public async Task Without_an_abort_any_handler_is_told_what_the_sender_was_answered(int status, bool rejected, TaskStatus expected)
    {
        var (context, server, timeout) = NewContextWithoutAnAbort();
        var acknowledgement = HttpResponseAcknowledgement.Start(context);

        timeout.Cancel();
        var decidedAtTheTimeout = acknowledgement.Acknowledged.IsCompleted;
        if (rejected)
            acknowledgement.Cancel();
        context.Response.StatusCode = status;
        server.Start();
        await server.EndAsync();

        decidedAtTheTimeout.Should().BeFalse("the response still goes out");
        acknowledgement.Acknowledged.Status.Should().Be(expected);
    }

    [Fact]
    public void A_lifetime_feature_derived_from_the_default_one_is_asked_to_abort()
    {
        var (context, _) = NewContext();
        using var timeout = new CancellationTokenSource();
        var request = new DerivedLifetimeFeature { RequestAborted = timeout.Token };
        context.Features.Set<IHttpRequestLifetimeFeature>(request);
        var acknowledgement = HttpResponseAcknowledgement.Start(context);
        Under(acknowledgement, new QaManualTimeProvider(), acceptsForward: true);

        timeout.Cancel();

        request.Aborts.Should().Be(1);
        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.Canceled);
    }

    private sealed class DerivedLifetimeFeature : HttpRequestLifetimeFeature, IHttpRequestLifetimeFeature
    {
        public int Aborts { get; private set; }

        void IHttpRequestLifetimeFeature.Abort() => Aborts++;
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
        context.Features.Set<IHttpResponseFeature>(request.Response);
        context.Features.Set<IHttpResponseBodyFeature>(new FakeBody(request));
        return (context, request);
    }

    /// <summary>A request on a server without a lifetime feature, and what cancels it: a token in the place of <c>RequestAborted</c>, as a request timeout puts there.</summary>
    private static (DefaultHttpContext Context, FakeRequest Server, CancellationTokenSource Timeout) NewContextWithoutAnAbort()
    {
        var (context, server) = NewContext();
        context.Features.Set<IHttpRequestLifetimeFeature>(null);
        var timeout = new CancellationTokenSource();
        context.RequestAborted = timeout.Token;
        context.Features.Get<IHttpRequestLifetimeFeature>().Should().BeOfType<HttpRequestLifetimeFeature>("precondition: ASP.NET Core supplied its default");
        return (context, server, timeout);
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

        public FakeRequest() => Response = new FakeResponse(this);

        public FakeResponse Response { get; }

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

        /// <summary>False: as AWS Lambda's server for a streamed response, <c>HasStarted</c> stays false once it was sent.</summary>
        public bool ReportsAStart { get; set; } = true;

        public Func<Task> Completing { get; set; } = static () => Task.CompletedTask;

        /// <summary>Runs inside an abort.</summary>
        public Action OnAbort { get; set; } = static () => { };

        public bool CancelsOnAbort { get; set; } = true;

        /// <summary>As Kestrel: marked as started first, then written, unless the request was aborted.</summary>
        public void Start()
        {
            foreach (var (callback, state) in Response.StartingCallbacks)
                callback(state).IsCompletedSuccessfully.Should().BeTrue();
            _started = ReportsAStart;
            lock (_output)
                StartedWithoutAnAbort = _aborts == 0;
        }

        /// <summary>The server ends the request: it runs the completion callbacks, last registered first, and waits for each.</summary>
        public async Task EndAsync()
        {
            foreach (var (callback, state) in Enumerable.Reverse(Response.Completed))
                await callback(state);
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

        public List<(Func<object, Task> Callback, object State)> Completed { get; } = new();

        public override void OnCompleted(Func<object, Task> callback, object state) => Completed.Add((callback, state));

        public List<(Func<object, Task> Callback, object State)> StartingCallbacks { get; } = new();

        public override void OnStarting(Func<object, Task> callback, object state) => StartingCallbacks.Add((callback, state));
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
