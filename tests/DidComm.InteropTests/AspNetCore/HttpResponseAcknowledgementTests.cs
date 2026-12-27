using AwesomeAssertions;
using DidComm.AspNetCore;
using DidComm.InteropTests.Mediator;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DidComm.InteropTests.AspNetCore;

/// <summary>
/// #98 FX-1 (PR #130 review P1): the decisions of <see cref="HttpResponseAcknowledgement"/> under a
/// deadline, on a bare <see cref="DefaultHttpContext"/> whose abort is recorded, with the deadline on
/// a hand-moved clock. The endpoint-level behaviour is in <c>MediatorAcknowledgementDeadlineTests</c>
/// (TestServer) and <c>MediatorAcknowledgementDeadlineKestrelTests</c> (Kestrel); these pin the orders
/// those cannot produce on demand.
/// </summary>
public sealed class HttpResponseAcknowledgementTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    [Fact]
    public void A_write_that_finished_wins_over_the_deadline_even_before_its_continuation_marked_it_handed_over()
    {
        var (context, lifetime) = NewContext();
        var time = new QaManualTimeProvider();
        var acknowledgement = HttpResponseAcknowledgement.Start(context);
        acknowledgement.WithDeadline(Results.StatusCode(StatusCodes.Status202Accepted), time, Deadline, new ResponseDeadlineLog(), logger: null);

        // The server took the whole response, but the result's continuation has not run yet.
        acknowledgement.Writing(Task.CompletedTask);
        time.Advance(Deadline);
        var abortsAtTheDeadline = lifetime.Aborts;
        var statusAtTheDeadline = acknowledgement.Acknowledged.Status;
        acknowledgement.HandedOver();

        abortsAtTheDeadline.Should().Be(0, "a response the server has taken is never aborted");
        statusAtTheDeadline.Should().NotBe(TaskStatus.Canceled);
        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.RanToCompletion);
        time.ScheduledTimers.Should().Be(0);
    }

    [Fact]
    public void A_write_still_pending_at_the_deadline_is_aborted_and_a_late_hand_over_cannot_acknowledge_it()
    {
        var (context, lifetime) = NewContext();
        var time = new QaManualTimeProvider();
        var acknowledgement = HttpResponseAcknowledgement.Start(context);
        acknowledgement.WithDeadline(Results.StatusCode(StatusCodes.Status202Accepted), time, Deadline, new ResponseDeadlineLog(), logger: null);
        var pending = new TaskCompletionSource();
        acknowledgement.Writing(pending.Task);

        time.Advance(Deadline - TimeSpan.FromTicks(1));
        var abortsBefore = lifetime.Aborts;
        time.Advance(TimeSpan.FromTicks(1));
        pending.SetResult(); // the server lets go of the write after the abort
        acknowledgement.HandedOver();

        abortsBefore.Should().Be(0);
        lifetime.Aborts.Should().Be(1);
        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.Canceled, "the deadline decided first");
        time.ScheduledTimers.Should().Be(0);
    }

    [Fact]
    public void Once_handed_over_neither_the_deadline_nor_a_later_abort_takes_the_acknowledgement_back()
    {
        var (context, lifetime) = NewContext();
        var time = new QaManualTimeProvider();
        var acknowledgement = HttpResponseAcknowledgement.Start(context);
        acknowledgement.WithDeadline(Results.StatusCode(StatusCodes.Status202Accepted), time, Deadline, new ResponseDeadlineLog(), logger: null);
        acknowledgement.Writing(Task.CompletedTask);

        acknowledgement.HandedOver();
        var timersAfterHandingOver = time.ScheduledTimers;
        lifetime.Abort(); // the client closes its connection while later completion callbacks run
        time.Advance(Deadline * 2);

        timersAfterHandingOver.Should().Be(0, "handing over disposes the deadline");
        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.RanToCompletion);
        lifetime.Aborts.Should().Be(1, "only the client's own abort");
    }

    [Fact]
    public void An_abort_before_the_hand_over_cancels_and_the_hand_over_then_changes_nothing()
    {
        var (context, lifetime) = NewContext();
        var time = new QaManualTimeProvider();
        var acknowledgement = HttpResponseAcknowledgement.Start(context);
        acknowledgement.WithDeadline(Results.StatusCode(StatusCodes.Status202Accepted), time, Deadline, new ResponseDeadlineLog(), logger: null);

        lifetime.Abort();
        acknowledgement.Writing(Task.CompletedTask);
        acknowledgement.HandedOver();
        time.Advance(Deadline);

        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.Canceled);
        lifetime.Aborts.Should().Be(1, "the deadline was disposed by the abort and never fired");
        time.ScheduledTimers.Should().Be(0);
    }

    // ---- a client that hangs up around the moment the server takes the response -----------------

    [Fact]
    public void An_abort_after_the_write_finished_does_not_cancel_even_before_its_continuation_marked_it_handed_over()
    {
        var (acknowledgement, lifetime, time) = NewUnderDeadline();
        acknowledgement.Completing(withoutBody: true);
        acknowledgement.Writing(Task.CompletedTask);

        lifetime.Abort(); // the client read its 202 and closed; the result's continuation has not run yet
        var statusAtTheAbort = acknowledgement.Acknowledged.Status;
        acknowledgement.HandedOver();

        statusAtTheAbort.Should().NotBe(TaskStatus.Canceled, "the server took the response before the client hung up");
        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.RanToCompletion);
        time.ScheduledTimers.Should().Be(0);
    }

    [Fact]
    public void An_abort_during_the_completing_call_does_not_cancel_when_the_call_returns_a_finished_write()
    {
        var (acknowledgement, lifetime, time) = NewUnderDeadline();
        acknowledgement.Completing(withoutBody: true);

        lifetime.Abort(); // the 202 is out and the client gone before CompleteAsync has returned
        var statusAtTheAbort = acknowledgement.Acknowledged.Status;
        acknowledgement.Writing(Task.CompletedTask);
        acknowledgement.HandedOver();

        statusAtTheAbort.Should().NotBe(TaskStatus.Canceled, "it is settled when the call returns");
        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.RanToCompletion);
        time.ScheduledTimers.Should().Be(0);
    }

    [Fact]
    public void An_abort_during_the_completing_call_cancels_when_the_call_returns_a_write_still_waiting()
    {
        var (acknowledgement, lifetime, time) = NewUnderDeadline();
        acknowledgement.Completing(withoutBody: true);
        var pending = new TaskCompletionSource();

        lifetime.Abort();
        acknowledgement.Writing(pending.Task); // a client that did not read: the server never took the response
        var statusWhenTheCallReturned = acknowledgement.Acknowledged.Status;
        pending.SetResult(); // the server lets go of the write after the abort
        acknowledgement.HandedOver();

        statusWhenTheCallReturned.Should().Be(TaskStatus.Canceled, "what the forward reserved is released at once, not at the deadline");
        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.Canceled);
        time.ScheduledTimers.Should().Be(0);
    }

    [Fact]
    public void An_abort_while_the_write_is_still_waiting_cancels_and_a_late_hand_over_cannot_acknowledge_it()
    {
        var (acknowledgement, lifetime, time) = NewUnderDeadline();
        var pending = new TaskCompletionSource();
        acknowledgement.Completing(withoutBody: true);
        acknowledgement.Writing(pending.Task);

        lifetime.Abort();
        var statusAtTheAbort = acknowledgement.Acknowledged.Status;
        pending.SetResult();
        acknowledgement.HandedOver();

        statusAtTheAbort.Should().Be(TaskStatus.Canceled);
        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.Canceled);
        time.ScheduledTimers.Should().Be(0);
    }

    [Fact]
    public void An_abort_made_before_completing_cancels_even_when_its_callback_has_not_run_yet()
    {
        var (context, lifetime) = NewContext();
        var time = new QaManualTimeProvider();
        var acknowledgement = HttpResponseAcknowledgement.Start(context);
        acknowledgement.WithDeadline(Results.StatusCode(StatusCodes.Status202Accepted), time, Deadline, new ResponseDeadlineLog(), logger: null);
        // Registered last, so it runs first: the token is cancelled, the acknowledgement's own callback still to come.
        context.RequestAborted.Register(() =>
        {
            acknowledgement.Completing(withoutBody: true);
            acknowledgement.Writing(Task.CompletedTask); // a server that swallows writes to a closed connection
            acknowledgement.HandedOver();
        });

        lifetime.Abort();

        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.Canceled, "the client was gone before its 202 was sent");
        time.ScheduledTimers.Should().Be(0);
    }

    [Fact]
    public void The_deadline_still_decides_a_completing_call_that_never_returns_although_the_client_hung_up_during_it()
    {
        var (acknowledgement, lifetime, time) = NewUnderDeadline();
        acknowledgement.Completing(withoutBody: true);
        lifetime.Abort();

        time.Advance(Deadline);
        var statusAtTheDeadline = acknowledgement.Acknowledged.Status;
        acknowledgement.Writing(Task.CompletedTask);
        acknowledgement.HandedOver();

        statusAtTheDeadline.Should().Be(TaskStatus.Canceled, "a reservation is never held past the deadline");
        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.Canceled);
        time.ScheduledTimers.Should().Be(0);
    }

    public enum CompletionEnd { Finished, Faulted, Throws }

    [Theory]
    [InlineData(CompletionEnd.Finished, TaskStatus.RanToCompletion)]
    [InlineData(CompletionEnd.Faulted, TaskStatus.Canceled)]
    [InlineData(CompletionEnd.Throws, TaskStatus.Canceled)]
    public async Task The_result_settles_an_abort_during_CompleteAsync_by_how_that_call_ends(CompletionEnd end, TaskStatus expected)
    {
        var (context, lifetime) = NewContext();
        context.RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider();
        context.Features.Set<IHttpResponseBodyFeature>(new AbortingCompletion(lifetime, end));
        var time = new QaManualTimeProvider();
        var acknowledgement = HttpResponseAcknowledgement.Start(context);
        var result = acknowledgement.WithDeadline(Results.StatusCode(StatusCodes.Status202Accepted), time, Deadline, new ResponseDeadlineLog(), logger: null);

        await result.ExecuteAsync(context); // a failed write of an aborted request is its end, not an error

        acknowledgement.Acknowledged.Status.Should().Be(expected);
        lifetime.Aborts.Should().Be(1, "only the client's own abort");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_request_timed_out_on_a_live_connection_sends_no_empty_202_but_a_body_already_sent_is_completed(bool withBody)
    {
        var (context, lifetime) = NewContext();
        context.RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider();
        var body = new TimingOutAtStart(lifetime);
        context.Features.Set<IHttpResponseBodyFeature>(body);
        var time = new QaManualTimeProvider();
        var acknowledgement = HttpResponseAcknowledgement.Start(context);
        var response = withBody ? Results.Bytes("delivery"u8.ToArray()) : Results.StatusCode(StatusCodes.Status202Accepted);

        await acknowledgement.WithDeadline(response, time, Deadline, new ResponseDeadlineLog(), logger: null).ExecuteAsync(context);

        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.Canceled, "the request was cancelled before its response was complete");
        body.Completed.Should().Be(withBody ? 1 : 0);
        lifetime.Aborts.Should().Be(withBody ? 0 : 1, "an empty 202 is withdrawn by aborting the request; a body has gone out already");
        time.ScheduledTimers.Should().Be(0);
    }

    [Fact]
    public void A_request_timed_out_while_its_empty_202_is_still_waiting_is_aborted_so_the_202_never_arrives_later()
    {
        var (acknowledgement, lifetime, time) = NewUnderDeadline();
        acknowledgement.Completing(withoutBody: true);
        acknowledgement.Writing(new TaskCompletionSource().Task);

        lifetime.TimeOut();

        acknowledgement.Acknowledged.Status.Should().Be(TaskStatus.Canceled);
        lifetime.Aborts.Should().Be(1);
        time.ScheduledTimers.Should().Be(0);
    }

    private static (HttpResponseAcknowledgement Acknowledgement, RecordingLifetime Lifetime, QaManualTimeProvider Time) NewUnderDeadline()
    {
        var (context, lifetime) = NewContext();
        var time = new QaManualTimeProvider();
        var acknowledgement = HttpResponseAcknowledgement.Start(context);
        acknowledgement.WithDeadline(Results.StatusCode(StatusCodes.Status202Accepted), time, Deadline, new ResponseDeadlineLog(), logger: null);
        return (acknowledgement, lifetime, time);
    }

    private static (DefaultHttpContext Context, RecordingLifetime Lifetime) NewContext()
    {
        var lifetime = new RecordingLifetime();
        var context = new DefaultHttpContext();
        context.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
        return (context, lifetime);
    }

    /// <summary>A response whose client hangs up during <c>CompleteAsync</c>, which then ends as told.</summary>
    private sealed class AbortingCompletion(RecordingLifetime lifetime, CompletionEnd end) : StreamResponseBodyFeature(System.IO.Stream.Null)
    {
        public override Task CompleteAsync()
        {
            lifetime.Abort();
            return end switch
            {
                CompletionEnd.Finished => Task.CompletedTask,
                CompletionEnd.Faulted => Task.FromException(new IOException("reset")),
                _ => throw new IOException("reset"),
            };
        }
    }

    /// <summary>A response whose request times out as it starts, and that counts its completions.</summary>
    private sealed class TimingOutAtStart(RecordingLifetime lifetime) : StreamResponseBodyFeature(System.IO.Stream.Null)
    {
        public int Completed { get; private set; }

        public override Task StartAsync(CancellationToken cancellationToken = default)
        {
            lifetime.TimeOut();
            return Task.CompletedTask;
        }

        public override Task CompleteAsync()
        {
            Completed++;
            return Task.CompletedTask;
        }
    }

    /// <summary>A request lifetime whose abort cancels <c>RequestAborted</c> at once (as the test server does) and is counted.</summary>
    private sealed class RecordingLifetime : IHttpRequestLifetimeFeature
    {
        private readonly CancellationTokenSource _aborted = new();
        private int _aborts;

        public CancellationToken RequestAborted
        {
            get => _aborted.Token;
            set => throw new NotSupportedException();
        }

        public int Aborts => Volatile.Read(ref _aborts);

        /// <summary>Cancel <c>RequestAborted</c> with the connection left open, as a request timeout does.</summary>
        public void TimeOut() => _aborted.Cancel();

        public void Abort()
        {
            Interlocked.Increment(ref _aborts);
            _aborted.Cancel();
        }
    }
}
