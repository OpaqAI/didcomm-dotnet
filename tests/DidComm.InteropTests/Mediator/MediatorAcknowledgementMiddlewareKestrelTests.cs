using System.IO.Pipelines;
using System.Net;
using AwesomeAssertions;
using DidComm.AspNetCore;
using DidComm.InteropTests.Transports;
using DidComm.Protocols.Routing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DidComm.InteropTests.Mediator;

/// <summary>
/// PR #151 reviews 1 to 3 (P1), on real Kestrel: a forward dropped as <c>Dropped-Unacknowledged</c> is
/// never paired with a 202 its sender can read, and none is relayed before the server has started its 202,
/// whatever middleware does to the response in between. Other middleware can change the
/// response's headers, replace its body, keep it back, and finish, fail or hold the call that completes it,
/// so none of those says whether the 202 went out. The endpoint asks the server instead: a response that
/// had not started when its request was cancelled is aborted and its forward dropped; one that had started
/// may be with the sender, so its forward is relayed.
/// </summary>
/// <remarks>
/// A "timeout" here is what <c>UseRequestTimeouts</c> does: a token of its own takes the place of
/// <c>RequestAborted</c> and is cancelled while the connection stays open.
/// </remarks>
[Collection(QaSerialTiming.Name)]
public sealed class MediatorAcknowledgementMiddlewareKestrelTests : IDisposable
{
    // Held for each test and put back when it ends (xunit disposes the instance after its test).
    private readonly IDisposable _floor = Qa.RaiseThreadPoolFloor();

    public void Dispose() => _floor.Dispose();

    // ---- cancelled before the response started: no 202, no relay ---------------------------------

    /// <summary>What the middleware does to the response whose request times out in <c>OnStarting</c>.</summary>
    public enum Shape
    {
        Unchanged,
        ContentLengthCleared,
        BodyBuffered,
        BodyBufferedAndContentLengthCleared,
        StartThrows,
    }

    public static TheoryData<Shape, bool> Shapes()
    {
        var data = new TheoryData<Shape, bool>();
        foreach (var shape in Enum.GetValues<Shape>())
        {
            data.Add(shape, false);
            data.Add(shape, true);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public async Task A_forward_whose_request_timed_out_before_its_202_started_is_dropped_and_its_sender_gets_no_202(Shape shape, bool http2)
    {
        await using var host = await DeadlineKestrelMediator.StartAsync(new QaManualTimeProvider(), http2);
        host.RunNextPostThrough(async (context, next) =>
        {
            var timeout = ReplaceRequestAborted(context);
            var response = context.Response;
            if (shape is Shape.StartThrows)
            {
                ReplaceBody(context, body => body.Start = async (_, _) =>
                {
                    await timeout.CancelAsync();
                    timeout.Token.ThrowIfCancellationRequested();
                });
            }
            else
            {
                response.OnStarting(async () =>
                {
                    await timeout.CancelAsync();
                    if (shape is Shape.ContentLengthCleared or Shape.BodyBufferedAndContentLengthCleared)
                        response.ContentLength = null;
                });
            }
            if (shape is Shape.BodyBuffered or Shape.BodyBufferedAndContentLengthCleared)
                response.Body = new BufferedStream(response.Body);
            await next(context);
        });

        var (status, outcomes, stored) = await PostForwardAsync(host);

        status.Should().BeNull("the connection is closed instead, so the sender knows to send again");
        outcomes.Should().Equal(ForwardOutcomes.DroppedUnacknowledged);
        stored.Should().Be(0);
    }

    /// <summary>
    /// The timeout comes after the handler took the forward and before the endpoint answers: on the
    /// endpoint's own log line in between.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_forward_whose_request_timed_out_as_its_handler_returned_is_dropped_and_its_sender_gets_no_202(bool http2)
    {
        await using var host = await DeadlineKestrelMediator.StartAsync(new QaManualTimeProvider(), http2);
        host.RunNextPostThrough((context, next) =>
        {
            var timeout = ReplaceRequestAborted(context);
            context.RequestServices = new ServicesWithALogHook(context.RequestServices, timeout.Cancel);
            return next(context);
        });

        var (status, outcomes, stored) = await PostForwardAsync(host);

        status.Should().BeNull();
        outcomes.Should().Equal(ForwardOutcomes.DroppedUnacknowledged);
        stored.Should().Be(0);
    }

    /// <summary>What a host's endpoint filter does with the result of a forward that was dropped while its handler ran.</summary>
    public enum Filter
    {
        AnswersWithItsOwnResult,
        ThrowsAndMiddlewareAnswers200,
        SendsTheResponseItself,
    }

    public static TheoryData<Filter, bool> Filters()
    {
        var data = new TheoryData<Filter, bool>();
        foreach (var filter in Enum.GetValues<Filter>())
        {
            data.Add(filter, false);
            data.Add(filter, true);
        }
        return data;
    }

    /// <summary>As above, and the endpoint's own result does not get to withdraw the 202: a filter comes first.</summary>
    [Theory]
    [MemberData(nameof(Filters))]
    public async Task A_filter_cannot_answer_2xx_for_a_forward_that_was_dropped_while_its_handler_ran(Filter filter, bool http2)
    {
        var filtered = 0;
        await using var host = await DeadlineKestrelMediator.StartAsync(new QaManualTimeProvider(), http2, async (invocation, next) =>
        {
            var result = await next(invocation);
            filtered++;
            switch (filter)
            {
                case Filter.AnswersWithItsOwnResult:
                    return Results.Ok();
                case Filter.ThrowsAndMiddlewareAnswers200:
                    throw new InvalidOperationException("a host's filter");
                default:
                    invocation.HttpContext.Response.StatusCode = StatusCodes.Status202Accepted;
                    await invocation.HttpContext.Response.CompleteAsync();
                    return result;
            }
        });
        host.RunNextPostThrough(async (context, next) =>
        {
            var timeout = ReplaceRequestAborted(context);
            context.RequestServices = new ServicesWithALogHook(context.RequestServices, timeout.Cancel);
            try
            {
                await next(context);
            }
            catch (InvalidOperationException)
            {
                context.Response.StatusCode = StatusCodes.Status200OK;
            }
        });

        var (status, outcomes, stored) = await PostForwardAsync(host);

        filtered.Should().Be(1, "precondition: the filter ran");
        status.Should().BeNull("a sender takes any 2xx for an accepted message");
        outcomes.Should().Equal(ForwardOutcomes.DroppedUnacknowledged);
        stored.Should().Be(0);
    }

    /// <summary>The timeout and the start of the response race here: either may win, but the two sides must agree.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_timeout_that_races_the_start_of_the_202_never_leaves_a_sender_with_a_202_for_a_dropped_forward(bool http2)
    {
        await using var host = await DeadlineKestrelMediator.StartAsync(new QaManualTimeProvider(), http2);
        var bob = await host.EnrolAsync();
        for (var i = 0; i < 20; i++)
        {
            var spin = i * 20;
            host.RunNextPostThrough((context, next) =>
            {
                var timeout = ReplaceRequestAborted(context);
                context.Response.OnStarting(() =>
                {
                    // Not awaited: the response starts while the token's callbacks run on another thread.
                    _ = timeout.CancelAsync();
                    Thread.SpinWait(spin);
                    return Task.CompletedTask;
                });
                return next(context);
            });
            var (forward, _) = await host.ForwardFromAliceAsync(bob);
            var storedBefore = host.Store.MessageCount;

            // On a connection of its own: the last round's abort may close its connection only now.
            var status = await StatusOrNullAsync(host, forward, ownConnection: true);
            await host.Handler.FlushAsync(MediatorTestServer.Timeout);
            await MediatorTestServer.WaitUntilAsync(() => host.Outcomes.Count == i + 1, "the forward has its outcome");

            // Round by round: in a total, a relayed forward without a 202 would hide a dropped one with a 202.
            var stored = host.Store.MessageCount - storedBefore;
            if (status is HttpStatusCode.Accepted)
                stored.Should().Be(1, $"the sender of round {i} holds a 202");
            host.Outcomes[i].Should().Be(stored == 1 ? ForwardOutcomes.Queued : ForwardOutcomes.DroppedUnacknowledged, $"round {i}");
        }
    }

    // ---- the response failed before it started: no 202, no relay --------------------------------

    public static TheoryData<bool, bool, bool> FailedStarts()
    {
        var data = new TheoryData<bool, bool, bool>();
        foreach (var inACallback in new[] { false, true })
        {
            foreach (var answers200 in new[] { false, true })
            {
                data.Add(inACallback, answers200, false);
                data.Add(inACallback, answers200, true);
            }
        }
        return data;
    }

    /// <summary>
    /// The start fails without a cancelled request, and middleware handles the exception: it leaves the
    /// response as it is, or answers 200 itself. A sender takes any 2xx for an accepted message.
    /// </summary>
    [Theory]
    [MemberData(nameof(FailedStarts))]
    public async Task A_202_that_failed_to_start_is_withdrawn_so_middleware_that_handles_the_failure_cannot_send_a_2xx(bool inACallback, bool answers200, bool http2)
    {
        await using var host = await DeadlineKestrelMediator.StartAsync(new QaManualTimeProvider(), http2);
        Exception? handled = null;
        host.RunNextPostThrough(async (context, next) =>
        {
            var body = context.Features.GetRequiredFeature<IHttpResponseBodyFeature>();
            if (inACallback)
                context.Response.OnStarting(() => throw new IOException("a callback of other middleware"));
            else
                ReplaceBody(context, b => b.Start = (_, _) => throw new IOException("a wrapper of other middleware"));
            handled = await Record.ExceptionAsync(() => next(context));
            context.Features.Set(body);
            if (answers200)
            {
                context.Response.Clear();
                await context.Response.WriteAsync("handled");
            }
        });

        var (status, outcomes, stored) = await PostForwardAsync(host);

        handled.Should().NotBeNull("a failure of a live request is still the host's to see");
        status.Should().BeNull("its forward was dropped, so the connection is closed");
        outcomes.Should().Equal(ForwardOutcomes.DroppedUnacknowledged);
        stored.Should().Be(0);
    }

    // ---- the response had started: relayed, however its completion ends -------------------------

    /// <summary>How <c>CompleteAsync</c> ends after the request timed out, without having reached the server.</summary>
    public enum Failure
    {
        Throws,
        CancelledTask,
        FaultedTask,
    }

    public static TheoryData<Failure, bool> Failures()
    {
        var data = new TheoryData<Failure, bool>();
        foreach (var failure in Enum.GetValues<Failure>())
        {
            data.Add(failure, false);
            data.Add(failure, true);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task A_202_that_started_is_finished_by_the_server_although_completing_it_failed_so_its_forward_is_relayed(Failure failure, bool http2)
    {
        await using var host = await DeadlineKestrelMediator.StartAsync(new QaManualTimeProvider(), http2);
        host.RunNextPostThrough((context, next) =>
        {
            var timeout = ReplaceRequestAborted(context);
            ReplaceBody(context, body => body.Complete = _ =>
            {
                timeout.Cancel();
                return failure switch
                {
                    Failure.Throws => throw new OperationCanceledException(timeout.Token),
                    Failure.CancelledTask => Task.FromCanceled(timeout.Token),
                    _ => Task.FromException(new IOException("a wrapper's own failure")),
                };
            });
            return next(context);
        });

        var (status, outcomes, stored) = await PostForwardAsync(host);

        status.Should().Be(HttpStatusCode.Accepted, "the server finishes a response that has started");
        outcomes.Should().Equal(ForwardOutcomes.Queued);
        stored.Should().Be(1);
    }

    /// <summary>What happens while other middleware keeps the completing call open after the 202 went out.</summary>
    public enum WhileOpen
    {
        TheClientHangsUp,
        TheRequestTimesOut,
        TheDeadlinePasses,
    }

    [Theory]
    [InlineData(WhileOpen.TheClientHangsUp, false)] // on HTTP/2 Kestrel reports no hang-up after a complete response
    [InlineData(WhileOpen.TheRequestTimesOut, false)]
    [InlineData(WhileOpen.TheRequestTimesOut, true)]
    [InlineData(WhileOpen.TheDeadlinePasses, false)]
    [InlineData(WhileOpen.TheDeadlinePasses, true)]
    public async Task A_202_the_sender_has_read_is_followed_by_the_relay_although_middleware_keeps_completing_it(WhileOpen happens, bool http2)
    {
        var time = new QaManualTimeProvider();
        await using var host = await DeadlineKestrelMediator.StartAsync(time, http2);
        var bob = await host.EnrolAsync();
        var (forward, _) = await host.ForwardFromAliceAsync(bob);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenSource? timeout = null;
        host.RunNextPostThrough((context, next) =>
        {
            timeout = ReplaceRequestAborted(context);
            // Registered before the endpoint's own callback, so it runs after it.
            timeout.Token.Register(() => cancelled.TrySetResult());
            ReplaceBody(context, body => body.Complete = async inner =>
            {
                await inner.CompleteAsync();
                sent.TrySetResult();
                await release.Task;
            });
            return next(context);
        });

        var response = await host.PostAsync(forward, closeAfterReading: happens is WhileOpen.TheClientHangsUp);
        await sent.Task.WaitAsync(MediatorTestServer.Timeout);
        switch (happens)
        {
            case WhileOpen.TheClientHangsUp:
                await cancelled.Task.WaitAsync(MediatorTestServer.Timeout);
                break;
            case WhileOpen.TheRequestTimesOut:
                await timeout!.CancelAsync();
                break;
            case WhileOpen.TheDeadlinePasses:
                time.Advance(DidCommEndpointRouteBuilderExtensions.ForwardResponseDeadline);
                await host.Handler.FlushAsync(MediatorTestServer.Timeout);
                host.Store.MessageCount.Should().Be(1, "a forward is held for its 202 no longer than the deadline");
                break;
        }
        release.SetResult();
        await host.Handler.FlushAsync(MediatorTestServer.Timeout);

        response.Status.Should().Be(HttpStatusCode.Accepted);
        host.Outcomes.Should().Equal(ForwardOutcomes.Queued);
        host.Store.MessageCount.Should().Be(1, "relayed, exactly once");
        await MediatorTestServer.WaitUntilAsync(() => time.ScheduledTimers == host.IdleTimers, "the 202's deadline is gone");
    }

    /// <summary>
    /// The write is stuck before the server got to finish the 202 (a client that does not read looks the
    /// same). At the deadline the connection is closed and the forward leaves the queue bound by being
    /// relayed: the server cannot tell this from the case above.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_202_still_stuck_at_the_deadline_is_aborted_and_its_forward_relayed_not_held(bool http2)
    {
        var time = new QaManualTimeProvider();
        await using var host = await DeadlineKestrelMediator.StartAsync(time, http2);
        var bob = await host.EnrolAsync();
        var (forward, _) = await host.ForwardFromAliceAsync(bob);
        var stuck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.RunNextPostThrough((context, next) =>
        {
            context.RequestAborted.Register(() => aborted.TrySetResult());
            ReplaceBody(context, body => body.Complete = async _ =>
            {
                stuck.TrySetResult();
                await aborted.Task;
            });
            return next(context);
        });

        var answer = StatusOrNullAsync(host, forward);
        await stuck.Task.WaitAsync(MediatorTestServer.Timeout);
        time.Advance(DidCommEndpointRouteBuilderExtensions.ForwardResponseDeadline - TimeSpan.FromTicks(1));
        var heldBefore = host.Handler.Outstanding;
        var abortedBefore = aborted.Task.IsCompleted;
        time.Advance(TimeSpan.FromTicks(1));
        await aborted.Task.WaitAsync(MediatorTestServer.Timeout);
        await host.Handler.FlushAsync(MediatorTestServer.Timeout);
        await answer; // a 202 or a closed connection: both agree with a relayed forward

        heldBefore.Should().Be(1);
        abortedBefore.Should().BeFalse();
        host.Handler.Outstanding.Should().Be(0);
        host.Outcomes.Should().Equal(ForwardOutcomes.Queued);
        host.Store.MessageCount.Should().Be(1);
        host.Logs.Entries.Should().ContainSingle(e => e.Contains("was not committed within its deadline", StringComparison.Ordinal));
    }

    // ---- middleware keeps the whole response back: relayed once the server starts the 202 --------

    /// <summary>What middleware does with the response it collected, after the endpoint returned.</summary>
    public enum Then
    {
        SendsIt,
        SendsItAfterATimeout,
        SendsItAfterTheDeadline,
        AnswersAnError,
        Throws,
    }

    public static TheoryData<Then, bool> Thens()
    {
        var data = new TheoryData<Then, bool>();
        foreach (var then in Enum.GetValues<Then>())
        {
            data.Add(then, false);
            data.Add(then, true);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Thens))]
    public async Task A_forward_whose_202_middleware_collected_is_relayed_only_if_the_server_starts_that_202(Then then, bool http2)
    {
        var time = new QaManualTimeProvider();
        await using var host = await DeadlineKestrelMediator.StartAsync(time, http2);
        var whileKept = (Started: true, Relayed: true, Held: -1, Stored: -1, Timers: -1);
        var abortedEarly = true;
        host.RunNextPostThrough(async (context, next) =>
        {
            var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            context.RequestAborted.Register(() => aborted.TrySetResult());
            var timeout = ReplaceRequestAborted(context);
            var body = context.Response.Body;
            var collected = new MemoryStream();
            context.Response.Body = collected;
            await next(context);

            // The flush waits for a forward that waits for its acknowledgement, and ends soon after one that does not.
            var flush = host.Handler.FlushAsync(MediatorTestServer.Timeout);
            var relayed = await Task.WhenAny(flush, Task.Delay(300)) == flush;
            whileKept = (context.Response.HasStarted, relayed, host.Handler.Outstanding, host.Store.MessageCount, time.ScheduledTimers);

            context.Response.Body = body;
            switch (then)
            {
                case Then.SendsItAfterATimeout:
                    await timeout.CancelAsync();
                    break;
                case Then.SendsItAfterTheDeadline:
                    time.Advance(DidCommEndpointRouteBuilderExtensions.ForwardResponseDeadline - TimeSpan.FromTicks(1));
                    abortedEarly = host.Handler.Outstanding != 1;
                    time.Advance(TimeSpan.FromTicks(1));
                    await aborted.Task.WaitAsync(MediatorTestServer.Timeout);
                    break;
                case Then.AnswersAnError:
                    context.Response.Clear();
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    return;
                case Then.Throws:
                    throw new IOException("a failure of other middleware");
            }
            collected.Position = 0;
            await collected.CopyToAsync(body);
        });

        var (status, outcomes, stored) = await PostForwardAsync(host);

        whileKept.Should().Be((false, false, 1, 0, host.IdleTimers + 1), "nothing was sent yet: the forward waits, under its deadline");
        status.Should().Be(then switch
        {
            Then.SendsIt => HttpStatusCode.Accepted,
            Then.AnswersAnError => HttpStatusCode.ServiceUnavailable,
            Then.Throws => HttpStatusCode.InternalServerError,
            _ => null, // the connection is closed
        });
        var accepted = then is Then.SendsIt;
        outcomes.Should().Equal(accepted ? ForwardOutcomes.Queued : ForwardOutcomes.DroppedUnacknowledged);
        stored.Should().Be(accepted ? 1 : 0, "a sender that got no 202 sends again");
        if (then is Then.SendsItAfterTheDeadline)
            abortedEarly.Should().BeFalse("it has the whole 10 s");
        await MediatorTestServer.WaitUntilAsync(() => time.ScheduledTimers == host.IdleTimers, "the 202's deadline is gone");
    }

    // ---- a server that cannot abort a request: the answer decides ---------------------------------

    /// <summary>When the request is cancelled.</summary>
    public enum Cancelled
    {
        Never,
        AsTheHandlerReturned,
        AfterTheEndpointMadeItsResult,
    }

    /// <summary>What the host's own code does with the response.</summary>
    public enum HostCode
    {
        LeavesIt,
        FilterAnswers202Itself,
        FilterThrowsAndMiddlewareAnswers200,
        CollectsItAndSendsIt,
        CollectsItAndSendsItAfterTheDeadline,
        CollectsItAndAnswers504,
        ThrowsAfterTheEndpoint,
        Answers503IfItHasNotStarted,
    }

    public static TheoryData<Cancelled, HostCode, bool> WithoutAnAbort()
    {
        var data = new TheoryData<Cancelled, HostCode, bool>();
        foreach (var cancelled in Enum.GetValues<Cancelled>())
        {
            foreach (var code in Enum.GetValues<HostCode>())
            {
                data.Add(cancelled, code, false);
                data.Add(cancelled, code, true);
            }
        }
        return data;
    }

    /// <summary>
    /// A server without a lifetime feature of its own (AWS Lambda's) gets ASP.NET Core's default one, whose
    /// <c>Abort()</c> does nothing, so no response can be withdrawn. Here that feature takes the place of
    /// Kestrel's.
    /// </summary>
    [Theory]
    [MemberData(nameof(WithoutAnAbort))]
    public async Task On_a_server_that_cannot_abort_a_forward_is_relayed_if_and_only_if_its_sender_is_answered_2xx(Cancelled cancelled, HostCode code, bool http2)
    {
        var time = new QaManualTimeProvider();
        using var timeout = new CancellationTokenSource();
        await using var host = await DeadlineKestrelMediator.StartAsync(time, http2, async (invocation, next) =>
        {
            var result = await next(invocation);
            if (cancelled is Cancelled.AfterTheEndpointMadeItsResult)
                timeout.Cancel();
            return code switch
            {
                HostCode.FilterAnswers202Itself => Results.StatusCode(StatusCodes.Status202Accepted),
                HostCode.FilterThrowsAndMiddlewareAnswers200 => throw new InvalidOperationException("a host's filter"),
                _ => result,
            };
        });
        host.RunNextPostThrough(async (context, next) =>
        {
            context.Features.Set<IHttpRequestLifetimeFeature>(new HttpRequestLifetimeFeature { RequestAborted = timeout.Token });
            if (cancelled is Cancelled.AsTheHandlerReturned)
                context.RequestServices = new ServicesWithALogHook(context.RequestServices, timeout.Cancel);
            var body = context.Response.Body;
            var collected = new MemoryStream();
            var collects = code is HostCode.CollectsItAndSendsIt or HostCode.CollectsItAndSendsItAfterTheDeadline or HostCode.CollectsItAndAnswers504;
            if (collects)
                context.Response.Body = collected;
            try
            {
                await next(context);
            }
            catch (InvalidOperationException) when (code is HostCode.FilterThrowsAndMiddlewareAnswers200)
            {
                context.Response.StatusCode = StatusCodes.Status200OK;
            }
            if (code is HostCode.ThrowsAfterTheEndpoint)
                throw new IOException("other middleware");
            if (code is HostCode.Answers503IfItHasNotStarted && !context.Response.HasStarted)
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            if (!collects)
                return;
            context.Response.Body = body;
            if (code is HostCode.CollectsItAndAnswers504)
            {
                context.Response.Clear();
                context.Response.StatusCode = StatusCodes.Status504GatewayTimeout;
                return;
            }
            if (code is HostCode.CollectsItAndSendsItAfterTheDeadline)
                time.Advance(DidCommEndpointRouteBuilderExtensions.ForwardResponseDeadline);
            collected.Position = 0;
            await collected.CopyToAsync(body);
        });

        var (status, outcomes, stored) = await PostForwardAsync(host);

        timeout.IsCancellationRequested.Should().Be(cancelled is not Cancelled.Never, "precondition: the request was cancelled when the case says so");
        status.Should().Be(code switch
        {
            HostCode.FilterThrowsAndMiddlewareAnswers200 => HttpStatusCode.OK,
            HostCode.CollectsItAndAnswers504 => HttpStatusCode.GatewayTimeout,
            HostCode.ThrowsAfterTheEndpoint => HttpStatusCode.InternalServerError,
            HostCode.Answers503IfItHasNotStarted => HttpStatusCode.ServiceUnavailable,
            _ => HttpStatusCode.Accepted,
        });
        var accepted = status is HttpStatusCode.OK or HttpStatusCode.Accepted;
        outcomes.Should().Equal(accepted ? ForwardOutcomes.Queued : ForwardOutcomes.DroppedUnacknowledged);
        stored.Should().Be(accepted ? 1 : 0, "a sender sends again unless it was answered 2xx");
        await MediatorTestServer.WaitUntilAsync(() => time.ScheduledTimers == host.IdleTimers, "the 202's deadline is gone");
    }

    // ---- helpers --------------------------------------------------------------------------------

    /// <summary>One forward from Alice to a new Bob: what its sender got (null: no response), and what became of it.</summary>
    private static async Task<(HttpStatusCode? Status, IReadOnlyList<string?> Outcomes, int Stored)> PostForwardAsync(DeadlineKestrelMediator host)
    {
        var bob = await host.EnrolAsync();
        var (forward, _) = await host.ForwardFromAliceAsync(bob);
        var status = await StatusOrNullAsync(host, forward);
        await host.Handler.FlushAsync(MediatorTestServer.Timeout);
        await MediatorTestServer.WaitUntilAsync(() => host.Outcomes.Count == 1, "the forward has its outcome");
        return (status, host.Outcomes, host.Store.MessageCount);
    }

    private static async Task<HttpStatusCode?> StatusOrNullAsync(DeadlineKestrelMediator host, string forward, bool ownConnection = false)
    {
        try
        {
            return (await host.PostAsync(forward, closeAfterReading: ownConnection)).Status;
        }
        catch (HttpRequestException)
        {
            return null;
        }
    }

    /// <summary>As the request timeouts middleware does: a linked token in the place of the server's own.</summary>
    private static CancellationTokenSource ReplaceRequestAborted(HttpContext context)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        context.Response.RegisterForDispose(timeout);
        context.RequestAborted = timeout.Token;
        return timeout;
    }

    private static void ReplaceBody(HttpContext context, Action<ShapedBody> shape)
    {
        var body = new ShapedBody(context.Features.GetRequiredFeature<IHttpResponseBodyFeature>());
        shape(body);
        context.Features.Set<IHttpResponseBodyFeature>(body);
    }

    /// <summary>The request's services, whose loggers run <paramref name="onFirstLine"/> on the first line written: the endpoint's, once the handler returned.</summary>
    private sealed class ServicesWithALogHook(IServiceProvider inner, Action onFirstLine) : IServiceProvider, ILoggerFactory, ILogger
    {
        private int _written;

        public object? GetService(Type serviceType) => serviceType == typeof(ILoggerFactory) ? this : inner.GetService(serviceType);

        public ILogger CreateLogger(string categoryName) => this;

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (Interlocked.Exchange(ref _written, 1) == 0)
                onFirstLine();
        }
    }

    /// <summary>A wrapper of the server's response body whose start and completion a test decides.</summary>
    private sealed class ShapedBody(IHttpResponseBodyFeature inner) : IHttpResponseBodyFeature
    {
        public Func<IHttpResponseBodyFeature, CancellationToken, Task> Start { get; set; } = static (body, ct) => body.StartAsync(ct);

        public Func<IHttpResponseBodyFeature, Task> Complete { get; set; } = static body => body.CompleteAsync();

        public Stream Stream => inner.Stream;

        public PipeWriter Writer => inner.Writer;

        public void DisableBuffering() => inner.DisableBuffering();

        public Task StartAsync(CancellationToken cancellationToken = default) => Start(inner, cancellationToken);

        public Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default)
            => inner.SendFileAsync(path, offset, count, cancellationToken);

        public Task CompleteAsync() => Complete(inner);
    }
}
