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
/// (<c>RequestAborted</c>) or when the endpoint turns the response into its uniform 400
/// (<see cref="Cancel"/>): the behaviour of every registry-aware endpoint since the acknowledgement
/// exists.
/// </para>
/// <para>
/// <strong>With a deadline</strong> (<see cref="WithDeadline"/>: the forward handler's 202, and the
/// mediator endpoint's returned 200) the endpoint completes the response itself
/// (<c>Response.CompleteAsync()</c>, inside its result), and the acknowledgement completes when that
/// call has ended, not when completion callbacks run: Kestrel runs those only after the response was
/// sent, one at a time and the last registered first, so <c>OnCompleted</c> says nothing about how long
/// ago the response left. A response still being written at the deadline (one one-shot timer on the
/// container's <see cref="TimeProvider"/>) belongs to a client that does not read: its request is
/// aborted (<see cref="HttpContext.Abort"/>) and the acknowledgement is decided then and there, so a
/// handler waiting on it holds what it reserved no longer than the deadline.
/// </para>
/// <para>
/// <strong>The forward's 202 never goes with a cancelled acknowledgement.</strong> A sender holding a 202
/// does not send again, so the acknowledgement may be cancelled only when no 202 can reach the sender.
/// One thing tells: whether the server had started the response (<c>Response.HasStarted</c>).
/// <list type="bullet">
/// <item><description><em>It had not</em> when the request was cancelled or the deadline passed: the
/// request is aborted, and <c>HasStarted</c> is read once more. A server marks a response as started
/// before it writes it, and writes nothing after an abort (Kestrel writes the headers and closes the
/// output under one lock), so a response that has not started after the abort never leaves: cancelled.
/// The sender sees its connection
/// closed and knows to send again. A 202 that failed to start is withdrawn in the same way, so other
/// middleware that handles the failure cannot answer 2xx in its place.</description></item>
/// <item><description><em>It had</em>, or it did during the abort: the sender may hold the 202, or still
/// get it, so the inbound is acknowledged, whether the write then finishes, fails, is cut off by the
/// client hanging up, or is still stuck at the deadline. A sender that got no 202 after all and sends
/// again is relayed twice; dropping would lose a message its sender believes was
/// accepted.</description></item>
/// </list>
/// Nothing else is asked, because nothing else can be trusted: other middleware can change the headers,
/// wrap the response body, and fail or hold the completing call, before or after the 202 went out. And a
/// cancelled <c>RequestAborted</c> does not mean that the client is gone: a host's request timeout
/// (<c>UseRequestTimeouts</c>) cancels it on a live connection. Any wrapper of the response body is
/// therefore supported. Middleware that puts its own <c>IHttpResponseFeature</c> or
/// <c>IHttpRequestLifetimeFeature</c> in the server's place is not, unless their <c>HasStarted</c> and
/// <c>Abort</c> stay the server's. Neither is middleware that starts the response before the endpoint
/// runs: it answers the sender before anything was accepted.
/// </para>
/// <para>
/// The acknowledgement is decided once, under one lock, and an abort that decides it is made under that
/// lock. The timer is disposed by whatever decides, so none outlives its request by more than its due
/// time. The timer callback never throws: one that throws would end the process.
/// </para>
/// </remarks>
internal sealed class HttpResponseAcknowledgement
{
    // The server's own objects, taken on the request's thread. HttpContext is not safe to use from
    // another thread, and it can be disposed while the server is still inside Abort (see TryAbort).
    private readonly IHttpResponseFeature _response;
    private readonly IHttpRequestLifetimeFeature _request;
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
    // The acknowledgement has been completed or cancelled (or the deadline is about to, under the lock).
    private bool _decided;
    // This class aborts, or has aborted, the request. RequestAborted follows, on some servers a moment later.
    private volatile bool _aborted;

    private HttpResponseAcknowledgement(IHttpResponseFeature response, IHttpRequestLifetimeFeature request)
    {
        _response = response;
        _request = request;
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
        context.Response.OnCompleted(static state =>
        {
            ((HttpResponseAcknowledgement)state).OnResponseCompleted();
            return Task.CompletedTask;
        }, acknowledgement);
        return acknowledgement;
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
        lock (_gate)
        {
            _acceptsForward = acceptsForward;
            if (!_decided && _deadline is null)
            {
                _dueTime = dueTime;
                _log = log;
                _logger = logger;
                try
                {
                    _deadline = time.CreateTimer(
                        static state => ((HttpResponseAcknowledgement)state!).OnDeadline(),
                        this,
                        dueTime > TimeSpan.Zero ? dueTime : TimeSpan.Zero,
                        Timeout.InfiniteTimeSpan);
                }
                catch (Exception)
                {
                    // A host TimeProvider that cannot create the timer: the response goes out without a
                    // deadline, as it would without this endpoint's bound.
                }
            }
        }
        return new HandedOverResult(this, response);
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

    /// <summary>The response has been handed to the transport: the deadline is over and the inbound is acknowledged.</summary>
    internal void HandedOver() => Acknowledge();

    /// <summary>
    /// Writing the response failed. A forward's 202 that can no longer be withdrawn may have been sent, and
    /// the server finishes it if it was not, so its inbound is acknowledged all the same.
    /// </summary>
    internal void Failed()
    {
        GiveUp();
        Acknowledge(); // unless that cancelled it
    }

    // The server has ended the response. With a deadline this was decided before.
    private void OnResponseCompleted() => Acknowledge();

    private void Acknowledge()
    {
        ITimer? deadline;
        lock (_gate)
        {
            if (!_decided)
            {
                _decided = true;
                _acknowledged.TrySetResult();
            }
            deadline = _deadline;
            _deadline = null;
        }
        deadline?.Dispose();
        _abortRegistration.Dispose();
    }

    /// <summary>
    /// The request was cancelled (the client closed its connection, or the host gave up on the request), or
    /// writing its response failed: cancel the acknowledgement, unless this is a forward's 202 that can no
    /// longer be withdrawn. Then how the write ends, or the deadline, decides.
    /// </summary>
    private void GiveUp()
    {
        ITimer? deadline;
        lock (_gate)
        {
            if (_decided || (_acceptsForward && !WithdrawUnlessStarted()))
                return;
            _decided = true;
            // Under the lock: the result looks at it to learn whether it may still send the 202.
            _acknowledged.TrySetCanceled();
            deadline = _deadline;
            _deadline = null;
        }
        deadline?.Dispose();
    }

    private void OnDeadline()
    {
        ITimer? deadline;
        var aborted = false;
        lock (_gate)
        {
            deadline = _deadline;
            _deadline = null;
            // A write that has ended is left to the result, even when its continuation has not run yet.
            if (!_decided && _writing is not { IsCompleted: true })
            {
                _decided = true; // first: the abort can run the request to its end before it returns
                aborted = TryAbort();
                if (_acceptsForward && (!aborted || _response.HasStarted))
                    _acknowledged.TrySetResult();
                else
                    _acknowledged.TrySetCanceled();
            }
        }
        deadline?.Dispose();
        if (aborted)
            _log?.Aborted(_logger, _dueTime);
    }

    /// <summary>
    /// Keep a response that has not started from ever being sent, by aborting its request.
    /// <c>HasStarted</c> is read again after the abort, because the response can start during it.
    /// </summary>
    /// <returns><c>true</c> when nothing of the response was or will be sent.</returns>
    private bool WithdrawUnlessStarted() => !_response.HasStarted && TryAbort() && !_response.HasStarted;

    /// <summary>
    /// Abort the request. Some servers (the test server, HTTP.sys) cancel <c>RequestAborted</c> inside the
    /// call. Whatever waits on it then goes on inside the call, too: the request can be over, and its
    /// <c>HttpContext</c> disposed, when this returns.
    /// </summary>
    private bool TryAbort()
    {
        _aborted = true; // first: a write that the abort ends must not be taken for a failure of its own
        try
        {
            _request.Abort();
            return true;
        }
        catch (Exception)
        {
            _aborted = false;
            return false; // the server refused: the response can still go out
        }
    }

    /// <summary>
    /// Writes the endpoint's response, starts and completes it, and then marks it handed over. A
    /// response without a body is sent with <c>Content-Length: 0</c>, as the server would have sent
    /// it. Starting it runs the <c>OnStarting</c> callbacks (on a server whose <c>CompleteAsync</c>
    /// does not, such as the test server, too); completing it waits until the server has taken the
    /// whole response. When the request was aborted (by the deadline, the client or the host), a
    /// failure while writing is the end of that request, not an error, and is not rethrown.
    /// </summary>
    private sealed class HandedOverResult(HttpResponseAcknowledgement owner, IResult response) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            // The request was cancelled while the handler ran, so its forward is dropped already.
            if (owner._acceptsForward && owner.Acknowledged.IsCanceled)
            {
                // Should the server refuse the abort, it answers with this instead of an empty 200.
                if (!owner.TryAbort())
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
