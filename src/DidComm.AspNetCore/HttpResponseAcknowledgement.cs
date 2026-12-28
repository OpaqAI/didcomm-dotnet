using DidComm.Protocols;
using DidComm.Protocols.Routing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;

namespace DidComm.AspNetCore;

/// <summary>
/// The transport acknowledgement of one request on the registry-aware HTTP endpoint
/// (<see cref="ProtocolContext.Acknowledged"/>), and, when the endpoint sets one, the deadline by
/// which its response must be handed to the transport.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Without a deadline</strong> (every response but the two below) <see cref="Acknowledged"/>
/// completes from <c>Response.OnCompleted</c> and is cancelled when the request aborts first
/// (<c>RequestAborted</c>; not on a server that cannot abort, see below) or when the endpoint turns the
/// response into its uniform 400 (<see cref="Cancel"/>).
/// </para>
/// <para>
/// <strong>With a deadline</strong> (<see cref="WithDeadline"/>: the forward handler's 202, and the
/// mediator endpoint's returned 200) the endpoint completes the response itself
/// (<c>Response.CompleteAsync()</c>, inside its result), and the acknowledgement completes when that
/// call has ended, not when completion callbacks run: Kestrel runs those only after the response was
/// sent, one at a time and the last registered first, so <c>OnCompleted</c> says nothing about how long
/// ago the response left. The call counts only if the server has started the response by then. Other
/// middleware can collect the whole response and send it later; until the server starts it, nothing was
/// handed over, and the acknowledgement stays open. A response still open at the deadline (one one-shot
/// timer on the container's <see cref="TimeProvider"/>) belongs to a client that does not read, or to
/// middleware that does not send it: its request is aborted (<see cref="HttpContext.Abort"/>) and the
/// acknowledgement decided then and there. (One case can take longer: a response that had not started,
/// on a server that runs the <c>RequestAborted</c> callbacks inside the abort, while a callback of the
/// host's does not return.)
/// </para>
/// <para>
/// <strong>A forward's 202 and its acknowledgement agree.</strong> A sender holding a 202 does not send
/// again, so the acknowledgement may be cancelled only when no 202 can reach the sender. One that got no
/// 202 does send again, so the inbound is not acknowledged before the server has started the 202. One
/// thing tells: whether the server had started the response (<c>Response.HasStarted</c>).
/// <list type="bullet">
/// <item><description><em>It had not</em> when the request was cancelled or the deadline passed: the
/// request is aborted, and <c>HasStarted</c> is read once more. A server marks a response as started
/// before it writes it, and writes nothing after an abort (Kestrel writes the headers and closes the
/// output under one lock), so a response that has not started after the abort never leaves: cancelled.
/// The sender sees its connection closed (HTTP/2: its stream reset) and knows to send again. A 202
/// that failed to start is withdrawn in the same way, so other middleware that handles the failure
/// cannot answer 2xx in its place.</description></item>
/// <item><description><em>It had</em>, or it did during the abort: the sender may hold the 202, or still
/// get it, so the inbound is acknowledged, whether the write then finishes, fails, is cut off by the
/// client hanging up, or is still stuck at the deadline. A sender that got no 202 after all and sends
/// again is relayed twice; dropping would lose a message its sender believes was accepted. That
/// includes a 202 that failed to start on a server which reports it as started all the same (the test
/// server and, by its source, HTTP.sys).</description></item>
/// <item><description><em>It started with another status than 2xx</em>, because other middleware
/// answered in the 202's place: the sender was told that its message was not taken, so the
/// acknowledgement is cancelled.</description></item>
/// </list>
/// When the server ends the response, only its status is asked: on a server that did not report a response
/// other middleware wrote as started, asking for that too would lose the forward. The price is one more way
/// to be relayed twice: HTTP.sys, by its source, runs the completion callbacks before it answers a failure,
/// so a 202 that middleware kept back and then failed to send still looks like one there.
/// </para>
/// <para>
/// <strong>A server that cannot abort a request.</strong> All of this needs an <c>Abort()</c> that works.
/// A server without an <c>IHttpRequestLifetimeFeature</c> of its own (AWS Lambda's) gets ASP.NET Core's
/// default one, whose <c>Abort()</c> does nothing. Nothing can be withdrawn there: the sender is answered
/// whatever was cancelled. So neither a cancelled request nor a failed write decides anything, the endpoint
/// leaves the response to the server, and the acknowledgement is decided when the server has ended it, by the
/// status it started with (<see cref="OnResponseStarting"/>): a 2xx acknowledges the inbound; anything else,
/// or a response that never started, cancels it. A forward still waiting at the deadline is acknowledged,
/// unless an error has started: its 202 can go out later, and dropping it could lose it. Its sender can
/// still be answered with an error after that and send again, or because a callback throws after the status
/// was read here as the response starts: then it is relayed twice. (When such a callback throws, Lambda's
/// server never runs the completion callbacks of a response it does not stream, so the deadline decides, and
/// an acknowledgement without a deadline stays open.)
/// </para>
/// <para>
/// A server whose own <c>Abort()</c> does nothing is not recognised, nor is a wrapper around the default
/// feature, and neither is supported. An <c>Abort()</c> that throws is noticed only then: if the forward was
/// dropped while its handler ran, the result answers 500, but a host's endpoint filter could still answer
/// 2xx in its place.
/// </para>
/// <para>
/// Nothing else is asked, because nothing else can be trusted: other middleware can change the headers,
/// wrap the response body, and fail or hold the completing call, before or after the 202 went out. And a
/// cancelled <c>RequestAborted</c> does not mean that the client is gone: a host's request timeout
/// (<c>UseRequestTimeouts</c>) cancels it on a live connection. Middleware may wrap the response body in
/// any way, but one that keeps the response back has the deadline to send it. Middleware that puts its
/// own <c>IHttpResponseFeature</c> or <c>IHttpRequestLifetimeFeature</c> in the server's place is not
/// supported, unless their <c>HasStarted</c>, <c>StatusCode</c> and <c>Abort</c> stay the server's.
/// Neither is middleware that starts the response before the endpoint runs: it answers the sender before
/// anything was accepted.
/// </para>
/// <para>
/// <strong>Threads.</strong> The acknowledgement is decided once. Whoever decides it claims the decision
/// under a lock, but aborts the request outside it: on some servers an abort runs other code, up to the
/// rest of the request, before it returns, and that code can wait for a thread that wants the lock (a
/// cancelled token's cleanup waits for the callbacks that are running). For the same reason nothing here
/// waits for its own callback to end. The request does not end before its abort has returned and is
/// decided (<see cref="OnResponseCompletedAsync"/>), because a server uses its request objects again. The
/// timer is disposed by whatever decides, so none outlives its request by more than its due time. The
/// timer callback never throws: one that throws would end the process.
/// </para>
/// </remarks>
internal sealed class HttpResponseAcknowledgement
{
    // The server's own objects, taken on the request's thread. HttpContext is not safe to use from
    // another thread, and it can be disposed while the server is still inside Abort (see TryAbort).
    private readonly IHttpResponseFeature _response;
    private readonly IHttpRequestLifetimeFeature _request;
    // False on a server that brings no lifetime feature: HttpContext supplies ASP.NET Core's default one
    // then, whose Abort() does nothing. The exact type, because a subclass can have an Abort() that works.
    private readonly bool _canAbort;
    // On a server that cannot abort: the status the response started with, and 0 before it starts.
    private volatile int _startedWith;
    private readonly TaskCompletionSource _acknowledged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _gate = new();
    private CancellationTokenRegistration _abortRegistration;
    private ITimer? _deadline;
    private TimeSpan _dueTime;
    private ResponseDeadlineLog? _log;
    private ILogger? _logger;
    // The response is the 202 that tells a sender its forward was taken.
    private bool _acceptsForward;
    // The response's completion (Response.CompleteAsync), once that call has returned it.
    private Task? _writing;
    // The acknowledgement has been completed or cancelled, or whoever set this is about to.
    private bool _decided;
    // Set by whoever decides by aborting the request; ends once the abort has returned and is decided.
    private TaskCompletionSource? _aborting;
    // This class aborts, or has aborted, the request. RequestAborted follows, on some servers a moment later.
    private volatile bool _aborted;

    private HttpResponseAcknowledgement(IHttpResponseFeature response, IHttpRequestLifetimeFeature request)
    {
        _response = response;
        _request = request;
        _canAbort = request.GetType() != typeof(HttpRequestLifetimeFeature);
    }

    /// <summary>Completes once the response has been handed to the transport; cancelled when it never will be.</summary>
    internal Task Acknowledged => _acknowledged.Task;

    /// <summary>
    /// Create the acknowledgement of <paramref name="context"/>'s request. Its abort registration is
    /// kept until the response is handed over or completes, not disposed when the endpoint returns:
    /// the response is written after the endpoint returns.
    /// </summary>
    /// <param name="context">The request.</param>
    internal static HttpResponseAcknowledgement Start(HttpContext context)
    {
        var requestAborted = context.RequestAborted; // first: it adds the feature on a server that has none
        var acknowledgement = new HttpResponseAcknowledgement(
            context.Features.GetRequiredFeature<IHttpResponseFeature>(),
            context.Features.GetRequiredFeature<IHttpRequestLifetimeFeature>());
        acknowledgement._abortRegistration = requestAborted.Register(
            static state => ((HttpResponseAcknowledgement)state!).GiveUp(), acknowledgement);
        context.Response.OnCompleted(static state => ((HttpResponseAcknowledgement)state).OnResponseCompletedAsync(), acknowledgement);
        if (!acknowledgement._canAbort)
            context.Response.OnStarting(static state => ((HttpResponseAcknowledgement)state).OnResponseStarting(), acknowledgement);
        return acknowledgement;
    }

    /// <summary>
    /// A server that cannot abort starts the response. Its status is read here because only here it is what
    /// the sender gets. For a streamed response, AWS Lambda's server does not report the start, so the status can
    /// still be changed after it was sent; and when the pipeline throws first, it sends an error of its own
    /// and leaves the status as it was.
    /// </summary>
    private Task OnResponseStarting()
    {
        _startedWith = _response.StatusCode;
        return Task.CompletedTask;
    }

    /// <summary>The response will not acknowledge the inbound (a client abort, or the uniform 400 after the handler ran).</summary>
    internal void Cancel() => _acknowledged.TrySetCanceled();

    /// <summary>
    /// Answer with <paramref name="response"/> under a deadline: the returned result writes it,
    /// completes the response and then completes the acknowledgement; if the response has not been
    /// handed to the transport within <paramref name="dueTime"/> from now (at once when it is zero or
    /// less), the request is aborted and the acknowledgement decided without it. Call once, after the
    /// handler ran. A <paramref name="time"/> that cannot create the timer leaves the response without a
    /// deadline; it is still completed here.
    /// </summary>
    /// <param name="response">The response the endpoint would have returned.</param>
    /// <param name="time">The container's clock.</param>
    /// <param name="dueTime">How long the response has to be handed to the transport.</param>
    /// <param name="log">The mapped endpoint's rate-limited abort line.</param>
    /// <param name="logger">Optional logger.</param>
    /// <param name="acceptsForward">
    /// Whether <paramref name="response"/> is the 202 that tells a sender its forward was taken, so that
    /// it must not go out once the acknowledgement was cancelled. A returned 200 is not withdrawn here:
    /// nothing waits on its acknowledgement, and what it carries stays queued until the client confirms
    /// it.
    /// </param>
    internal IResult WithDeadline(IResult response, TimeProvider time, TimeSpan dueTime, ResponseDeadlineLog log, ILogger? logger, bool acceptsForward)
    {
        bool dropped;
        lock (_gate)
        {
            _acceptsForward = acceptsForward;
            _dueTime = dueTime;
            _log = log;
            _logger = logger;
            // The request was cancelled while the handler ran, so its forward is dropped already.
            dropped = acceptsForward && _acknowledged.Task.IsCanceled;
        }
        if (dropped)
            TryAbort(); // here, not in the result: a host's endpoint filter can put another in its place
        else
            Arm(time, dueTime > TimeSpan.Zero ? dueTime : TimeSpan.Zero);
        // A server that cannot abort sends the response itself, when everything after the endpoint has run:
        // starting it here would only add ways to fail after the forward was acknowledged.
        return _canAbort ? new HandedOverResult(this, response) : response;
    }

    // The timer is created outside the lock: a host's TimeProvider may run one that is due inside the call.
    private void Arm(TimeProvider time, TimeSpan dueTime)
    {
        ITimer? deadline;
        try
        {
            deadline = time.CreateTimer(static state => ((HttpResponseAcknowledgement)state!).OnDeadline(), this, dueTime, Timeout.InfiniteTimeSpan);
        }
        catch (Exception)
        {
            // A host TimeProvider that cannot create the timer: the response goes out without a
            // deadline, as it would without this endpoint's bound.
            return;
        }
        lock (_gate)
        {
            if (!_decided)
            {
                _deadline = deadline;
                return;
            }
        }
        deadline.Dispose(); // it fired, or the request was cancelled, meanwhile
    }

    /// <summary>
    /// The call that completes the response has returned <paramref name="completion"/>. Once that has
    /// ended, the deadline leaves the response alone: the result is about to decide.
    /// </summary>
    internal void Writing(Task completion)
    {
        lock (_gate)
            _writing = completion;
    }

    /// <summary>
    /// The response has been completed. If the server has started it, it is handed to the transport: the
    /// deadline is over and the inbound is acknowledged. If not, other middleware kept it: the deadline, a
    /// cancelled request or the end of the response decides, whichever comes first.
    /// </summary>
    internal void HandedOver()
    {
        lock (_gate)
        {
            if (!_response.HasStarted)
            {
                _writing = null; // what ended was not the server's write
                return;
            }
        }
        Acknowledge();
    }

    /// <summary>
    /// Writing the response failed. A forward's 202 that can no longer be withdrawn may have been sent, or
    /// may still be, so its inbound is acknowledged all the same.
    /// </summary>
    internal void Failed()
    {
        GiveUp();
        Acknowledge(); // unless that decided it
    }

    /// <summary>
    /// The server has ended the response, whoever wrote it. The server waits for the returned task before
    /// it uses the request's objects for another request, so an abort still running on another thread
    /// cannot hit that one, nor take its state for this one's.
    /// </summary>
    private Task OnResponseCompletedAsync()
    {
        Acknowledge();
        lock (_gate)
            return _aborting?.Task ?? Task.CompletedTask;
    }

    /// <summary>
    /// The response is with the server: acknowledge the inbound, unless this is a forward whose sender was
    /// answered with an error. On a server that cannot abort, that holds for every handler, because no
    /// cancelled request has cancelled the acknowledgement there.
    /// </summary>
    private void Acknowledge()
    {
        ITimer? deadline;
        lock (_gate)
        {
            if (!_decided)
            {
                _decided = true;
                if ((_acceptsForward || !_canAbort) && !AnswersSuccess)
                    _acknowledged.TrySetCanceled();
                else
                    _acknowledged.TrySetResult();
            }
            deadline = _deadline;
            _deadline = null;
        }
        deadline?.Dispose();
        _abortRegistration.Unregister(); // Dispose would wait for a callback running on another thread
    }

    /// <summary>
    /// The request was cancelled (the client closed its connection, or the host gave up on the request), or
    /// writing its response failed: cancel the acknowledgement, and withdraw a forward's 202. If that can no
    /// longer be withdrawn, how the write ends, or the deadline, decides. On a server that cannot abort,
    /// nothing can be withdrawn and the sender is still answered, so this decides nothing there.
    /// </summary>
    private void GiveUp()
    {
        if (!_canAbort)
            return;
        ITimer? deadline;
        TaskCompletionSource aborting;
        lock (_gate)
        {
            if (!_acceptsForward)
            {
                // A returned 200 may still go out, and keeps its deadline. A forward's 202 may yet come:
                // WithDeadline looks at this under the lock.
                _acknowledged.TrySetCanceled();
                return;
            }
            if (_decided || _response.HasStarted)
                return;
            _decided = true;
            aborting = _aborting = NewAborting();
            deadline = _deadline;
            _deadline = null;
        }
        deadline?.Dispose();
        AbortAndDecide(aborting);
    }

    private void OnDeadline()
    {
        ITimer? deadline;
        TaskCompletionSource? aborting = null;
        lock (_gate)
        {
            deadline = _deadline;
            _deadline = null;
            // A write that has ended is left to the result, even when its continuation has not run yet.
            var ended = _writing is { IsCompleted: true } && _response.HasStarted;
            if (!_decided && !ended)
            {
                _decided = true;
                aborting = _aborting = NewAborting();
            }
        }
        deadline?.Dispose();
        if (aborting is not null && AbortAndDecide(aborting))
            _log?.Aborted(_logger, _dueTime);
    }

    // The server goes on elsewhere, not inside the deadline's callback or a cancelled token's.
    private static TaskCompletionSource NewAborting() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Abort the request, and acknowledge a forward only if its 202 may reach the sender: it had started, or
    /// did during the abort, or the server refused the abort, or it cannot abort and has not started the
    /// response, whose status can still change. Call without the lock, after claiming the
    /// decision under it.
    /// </summary>
    /// <returns><c>true</c> when the request was aborted.</returns>
    private bool AbortAndDecide(TaskCompletionSource aborting)
    {
        // The sender may hold it already, so this does not wait for the abort, which other code can hold up.
        if (_acceptsForward && AnswersSuccess && _response.HasStarted)
            _acknowledged.TrySetResult();
        var aborted = TryAbort();
        var stillOpen = !_canAbort && _startedWith == 0;
        if (_acceptsForward && (stillOpen || (AnswersSuccess && (!aborted || _response.HasStarted))))
            _acknowledged.TrySetResult();
        else
            _acknowledged.TrySetCanceled();
        aborting.SetResult();
        return aborted;
    }

    // The status of the response, or, before it started, the one it would start with. On a server that cannot
    // abort, only the one it started with.
    private bool AnswersSuccess => (_canAbort ? _response.StatusCode : _startedWith) is >= 200 and < 300;

    /// <summary>
    /// Abort the request. Some servers (the test server, HTTP.sys) cancel <c>RequestAborted</c> inside the
    /// call. Whatever waits on it then goes on inside the call, too: the request can be over, and its
    /// <c>HttpContext</c> disposed, when this returns.
    /// </summary>
    /// <returns><c>false</c> when the server cannot abort or refused to: the response can still go out.</returns>
    private bool TryAbort()
    {
        if (!_canAbort)
            return false;
        _aborted = true; // first: a write that the abort ends must not be taken for a failure of its own
        try
        {
            _request.Abort();
            return true;
        }
        catch (Exception)
        {
            _aborted = false;
            return false;
        }
    }

    /// <summary>
    /// Writes the endpoint's response, starts and completes it, and then marks it handed over. A
    /// response without a body is sent with <c>Content-Length: 0</c>, as the server would have sent
    /// it. Starting it runs the <c>OnStarting</c> callbacks (on a server whose <c>CompleteAsync</c>
    /// does not, such as the test server, too); completing it waits until the server has taken the
    /// whole response, if only into its own buffers (Kestrel's HTTP/2 takes a body of less than 4 KB
    /// at once, whether or not the client reads). When the request was aborted (by the deadline, the
    /// client or the host), a failure while writing is the end of that request, not an error, and is not
    /// rethrown.
    /// </summary>
    private sealed class HandedOverResult(HttpResponseAcknowledgement owner, IResult response) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            // The forward is dropped already, and its request aborted.
            if (owner._acceptsForward && owner.Acknowledged.IsCanceled)
            {
                // Should the server have refused the abort, it answers with this instead of an empty 200.
                if (!owner._aborted)
                    httpContext.Response.StatusCode = StatusCodes.Status500InternalServerError;
                return;
            }
            try
            {
                await response.ExecuteAsync(httpContext).ConfigureAwait(false);
                if (!httpContext.Response.HasStarted && httpContext.Response.ContentLength is null)
                    httpContext.Response.ContentLength = 0;
                await httpContext.Response.StartAsync().ConfigureAwait(false);
                var completion = httpContext.Response.CompleteAsync();
                owner.Writing(completion);
                await completion.ConfigureAwait(false);
            }
            catch (Exception)
            {
                var over = owner._aborted || httpContext.RequestAborted.IsCancellationRequested;
                owner.Failed();
                if (over)
                    return;
                throw;
            }
            owner.HandedOver();
        }
    }
}

/// <summary>
/// The response-deadline line of one mapped endpoint. Any client can make a response miss its
/// deadline (by not reading it), so the line is rate-limited: the first and every 1000th at Warning,
/// the others at Debug. It carries no wire value.
/// </summary>
internal sealed class ResponseDeadlineLog
{
    private long _aborts;

    /// <summary>Count one abort and write its line.</summary>
    /// <param name="logger">Optional logger.</param>
    /// <param name="dueTime">The deadline the response missed.</param>
    internal void Aborted(ILogger? logger, TimeSpan dueTime)
    {
        var level = RateLimitedLog.Level(ref _aborts, LogLevel.Warning, out var count);
        SafeLog.Write(logger, level,
            "DidComm receive: a response was not committed within its deadline ({DeadlineSeconds} s) and its request was aborted; {Count} so far.",
            Math.Round(dueTime.TotalSeconds, 3), count);
    }
}
