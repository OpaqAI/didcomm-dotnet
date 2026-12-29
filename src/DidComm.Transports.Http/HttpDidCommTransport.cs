using System.Net;
using System.Net.Http.Headers;
using DidComm.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace DidComm.Transports.Http;

/// <summary>
/// HTTPS-flavored <see cref="IDidCommTransport"/> (PRD §9.2 / FR-TRN-04..08). Sends one packed
/// envelope per <c>HTTP POST</c>; treats any 2xx as success (FR-TRN-05); follows 307 redirects
/// only (FR-TRN-06) and refuses 301/308 + non-2xx with <see cref="TransportException"/>; and
/// retries, breaks the circuit and times out each attempt through its own Polly resilience
/// pipelines (FR-TRN-08), one per endpoint address, built from <see cref="HttpTransportOptions"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Where the connection guarantees come from.</b> The transport sends through the named
/// <c>"didcomm"</c> client of the <see cref="IHttpClientFactory"/> it is given. Three guarantees
/// belong to that client's handler as <see cref="HttpDidCommBuilderExtensions.UseHttpTransport"/>
/// configures it, not to this class: only 307 redirects are followed (the handler never follows
/// one on its own), every connection is checked against the
/// <see cref="HttpTransportOptions.OutboundEndpointPolicy"/> when it opens (the first and each
/// followed 307), and no proxy from the environment is used (FR-TRN-13). Register the transport
/// with <c>UseHttpTransport()</c> to get them. A transport built by hand with the public
/// constructor gets whatever its client does: over a client the host set up another way (for
/// example <c>AddHttpClient()</c> with its default handler, which follows 301, 302 and 308
/// redirects itself, checks no address and uses the environment's proxy), those redirects are
/// followed before this class sees them and no address is checked when a connection opens.
/// </para>
/// <para>
/// Delivery-only (FR-TRN-03) unless the request asks for an in-band response
/// (<see cref="TransportRequest.MaxResponseBytes"/>, set by <c>DidCommClient.SendAsync</c> for a
/// return-route send, FR-RR-07): a final <c>200</c> with a DIDComm <c>Content-Type</c> then has its
/// body read, capped and time-bounded, into <see cref="TransportResult.ResponsePayload"/>. Any other
/// response body is never read.
/// </para>
/// <para>
/// A send that fails without an HTTP answer (the circuit breaker of the address is open, no answer came
/// in time, the connection failed, the host's own handler or its factory threw) is a
/// <see cref="TransportException"/> too, with no
/// <see cref="TransportException.HttpStatusCode"/> and the original exception as its
/// <see cref="Exception.InnerException"/>.
/// </para>
/// <para>
/// Its own log lines carry the scheme and the status, or the type of the exception that ended the send,
/// never the endpoint URI: an endpoint can be a secret (a capability URL) or identify a recipient.
/// The <see cref="IHttpClientFactory"/> request
/// logging of the framework (categories <c>System.Net.Http.HttpClient.*</c>) writes the full URI at
/// Information; filter those categories where endpoints must not reach the logs. A
/// <see cref="TransportException"/>'s message, or that of the exception inside it, can name the
/// endpoint, so log such an exception by its type.
/// </para>
/// </remarks>
/// <example>
/// Sends the packed envelope in <c>samples/04-MediatorAgent</c> and <c>samples/02-Cookbook</c> (section P).
/// </example>
public sealed class HttpDidCommTransport : IDidCommTransport
{
    /// <summary>Named <see cref="IHttpClientFactory"/> client used by this transport.</summary>
    public const string HttpClientName = "didcomm";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly HttpTransportOptions _options;
    private readonly HttpDestinationPipelines _pipelines;
    private readonly ILogger<HttpDidCommTransport> _logger;

    // Only ever asked whether it is disposed; null for a transport built by hand.
    private readonly IServiceProvider? _container;
    // Non-null only with a TrustedProxy: the connect-time pin then sees the proxy's socket, so the
    // checks that need no socket run here, on every hop, before the request is sent.
    private readonly OutboundEndpointGuard? _destinationCheck;

    /// <summary>Initialize the transport with a factory and bound options.</summary>
    /// <param name="httpClientFactory">Factory for the named <c>"didcomm"</c> HTTP client. The 307-only redirect rule, the connect-time address check and direct connections come from that client's handler as <see cref="HttpDidCommBuilderExtensions.UseHttpTransport"/> configures it; with a client set up another way the transport gets whatever that client does (see the class remarks).</param>
    /// <param name="options">Bound <see cref="HttpTransportOptions"/>.</param>
    /// <param name="logger">Optional logger; pass <see cref="NullLogger{T}.Instance"/> outside DI.</param>
    /// <remarks>
    /// Prefer <see cref="HttpDidCommBuilderExtensions.UseHttpTransport"/>, which registers the
    /// transport together with the client it relies on. Built by hand, the transport is only as
    /// careful as the <c>"didcomm"</c> client of <paramref name="httpClientFactory"/>.
    /// <para>
    /// With <see cref="HttpTransportOptions.TrustedProxy"/> set, the destination check uses
    /// <see cref="HttpTransportOptions.OutboundEndpointPolicy"/>, or the default policy when it is
    /// unset (built this way, the transport does not see <c>DidCommOptions</c>; the
    /// <see cref="HttpDidCommBuilderExtensions.UseHttpTransport"/> registration inherits it).
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException"><see cref="HttpTransportOptions.TrustedProxy"/> is set but invalid.</exception>
    public HttpDidCommTransport(
        IHttpClientFactory httpClientFactory,
        IOptions<HttpTransportOptions> options,
        ILogger<HttpDidCommTransport>? logger = null)
        : this(
            httpClientFactory,
            options,
            logger,
            TrustedProxyRoute.From(options?.Value.TrustedProxy),
            options?.Value.OutboundEndpointPolicy ?? new OutboundEndpointPolicy())
    {
    }

    /// <summary>The DI registration's constructor: the container's proxy snapshot and inherited policy.</summary>
    /// <param name="httpClientFactory">Factory for the named <c>"didcomm"</c> HTTP client.</param>
    /// <param name="options">Bound <see cref="HttpTransportOptions"/>.</param>
    /// <param name="logger">Optional logger.</param>
    /// <param name="route">The checked <see cref="HttpTransportOptions.TrustedProxy"/>, or <c>null</c> for direct connections.</param>
    /// <param name="policy">The resolved outbound-endpoint policy.</param>
    /// <param name="container">The container the client factory comes from, or <c>null</c> when it is not known (a transport built by hand).</param>
    internal HttpDidCommTransport(
        IHttpClientFactory httpClientFactory,
        IOptions<HttpTransportOptions> options,
        ILogger<HttpDidCommTransport>? logger,
        TrustedProxyRoute? route,
        OutboundEndpointPolicy policy,
        IServiceProvider? container = null)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(options);
        _httpClientFactory = httpClientFactory;
        _options = options.Value;
        _destinationCheck = route is null ? null : new OutboundEndpointGuard(policy);
        _container = container;
        _logger = logger ?? NullLogger<HttpDidCommTransport>.Instance;
        _pipelines = new HttpDestinationPipelines(
            HttpResiliencePipelineFactory.Create(_options),
            withoutBreaker: HttpResiliencePipelineFactory.Create(_options, circuitBreaker: false)());
    }

    /// <inheritdoc />
    public string Scheme => "https";

    /// <inheritdoc />
    public bool CanHandle(Uri endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        foreach (var allowed in _options.AllowedSchemes)
        {
            if (string.Equals(endpoint.Scheme, allowed, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <inheritdoc />
    /// <exception cref="TransportException">
    /// The send failed. With an <see cref="TransportException.HttpStatusCode"/>: the endpoint answered,
    /// and not with a 2xx (a redirect that is not followed included). Without one: the endpoint's scheme
    /// is not allowed; the address, or the one a 307 names, names no host; through a
    /// <see cref="HttpTransportOptions.TrustedProxy"/>, the outbound guard
    /// refused the destination before the request went out; or the request got no answer, because the
    /// circuit breaker of the address is open, no answer came in time, the outbound guard refused the
    /// address as the connection opened, the connection failed, or a handler of the host, or the factory
    /// that builds it, threw. In that last case the exception is always one of this transport's own, with the
    /// original, of whatever type, as its <see cref="Exception.InnerException"/>: a
    /// <see cref="TransportException"/> from inside a handler or from the guard is in there too, so a
    /// status is only ever what the endpoint answered. The endpoint may have received the message all
    /// the same. An open breaker fails at once, so wait before the next try at that address:
    /// <see cref="BrokenCircuitException.RetryAfter"/> on the exception inside, when set, says how long.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled before the endpoint answered, or while a returned body was read. Whatever else the send failed with at that point is the <see cref="Exception.InnerException"/>.</exception>
    /// <exception cref="FormatException"><see cref="TransportRequest.MediaType"/> is not a media type; nothing was sent.</exception>
    /// <exception cref="ObjectDisposedException">
    /// The service container the transport was registered in is disposed, and the send needed it. A
    /// client handler that is already built goes on serving after that, so this can come only later,
    /// when the handler has to be built again. The original is the <see cref="Exception.InnerException"/>.
    /// Any other disposed object under a send is a
    /// <see cref="TransportException"/> like every other failure; so is every one for a transport built
    /// without a container.
    /// </exception>
    public async Task<TransportResult> SendAsync(TransportRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Endpoint);

        if (!CanHandle(request.Endpoint))
        {
            throw new TransportException(
                $"HttpDidCommTransport refuses scheme '{request.Endpoint.Scheme}'. Allowed schemes: [{string.Join(", ", _options.AllowedSchemes)}].",
                httpStatusCode: null,
                scheme: request.Endpoint.Scheme);
        }

        // The media type is the caller's own argument: one that does not parse is a FormatException
        // here, not a failed send.
        _ = MediaTypeHeaderValue.Parse(request.MediaType);

        HttpClient? httpClient = null;
        var currentUri = request.Endpoint;

        for (var hop = 0; hop <= _options.MaxRedirectHops; hop++)
        {
            // FR-TRN-13: this hop's address must have a host, whatever the policy says. Through a
            // TrustedProxy, its destination is vetted here too, before anything is sent.
            // Deterministic, so it is thrown before the pipeline: never retried, never counted. This
            // refusal is our own answer, so it is not mapped below.
            try
            {
                OutboundEndpointGuard.RequireHost(currentUri);
                if (_destinationCheck is not null)
                    await _destinationCheck.ValidateAsync(currentUri, ct).ConfigureAwait(false);
            }
            catch (TransportException ex) when (ct.IsCancellationRequested)
            {
                throw Cancelled(ex, ct);
            }

            // Build a fresh HttpRequestMessage on every Polly attempt — the BCL HttpClient
            // refuses to re-send the same instance, so the retry loop would otherwise fail
            // on the second attempt with "request has already been sent".
            var uriForCallback = currentUri;
            HttpResponseMessage response;
            // All host and library code that runs before the answer is in here. Nothing it throws is
            // handed on: which of its requests failed cannot be told from an exception, so the caller
            // gets one of ours with the original inside. Only the caller's own cancellation goes through.
            try
            {
                // Host code can run and fail here on any send, not only the first: IHttpClientFactory
                // rebuilds the handler when its lifetime ends.
                var client = httpClient ??= _httpClientFactory.CreateClient(HttpClientName);
                response = await _pipelines.For(currentUri)
                    .ExecuteAsync(async token =>
                    {
                        var httpRequest = BuildRequest(uriForCallback, request);
                        return HttpDestinationPipelines.StatusOnly(await client.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false));
                    }, ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                throw FailureForCaller(ex, currentUri.Scheme, ct);
            }

            try
            {
                var status = (int)response.StatusCode;
                if (status >= 200 && status < 300)
                    return await AcceptedAsync(response, status, currentUri, request, ct).ConfigureAwait(false);

                // FR-TRN-06: only the 307 (Temporary Redirect) is followed. 308 Permanent Redirect
                // and 301 Moved Permanently are explicitly refused — endpoint discovery happens at
                // the DID-resolution layer, not at HTTP redirect time.
                // The peer writes the Location: one that gives no usable URI is refused below.
                if (response.StatusCode == HttpStatusCode.TemporaryRedirect
                    && UntrustedUri.TryReadLocation(currentUri, response.Headers, out var next))
                {
                    currentUri = next;
                    if (!CanHandle(currentUri))
                    {
                        throw new TransportException(
                            $"HTTP 307 redirected to disallowed scheme '{currentUri.Scheme}'.",
                            httpStatusCode: status,
                            scheme: currentUri.Scheme);
                    }
                    continue;
                }

                throw new TransportException(
                    $"HTTP POST to '{currentUri}' failed with status {status} ({response.ReasonPhrase}). " +
                    (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.PermanentRedirect
                        ? "301/308 redirects are not followed per FR-TRN-06."
                        : "Non-2xx responses are surfaced after the retry budget is exhausted."),
                    httpStatusCode: status,
                    scheme: currentUri.Scheme);
            }
            finally
            {
                response.DisposeQuietly();
            }
        }

        throw new TransportException(
            $"HTTP send exceeded {_options.MaxRedirectHops} redirect hops starting from '{request.Endpoint}'.",
            httpStatusCode: 307,
            scheme: request.Endpoint.Scheme);
    }

    /// <summary>
    /// What the caller of a send gets for an exception that ended it before an answer: always a new
    /// exception with <paramref name="ex"/> inside. Its type is decided by a state (the caller's token,
    /// the container), never by <paramref name="ex"/> alone, which a host's handler can make of any type.
    /// The messages are fixed text: they name no endpoint and repeat nothing of <paramref name="ex"/>.
    /// </summary>
    /// <param name="ex">The exception that ended the send.</param>
    /// <param name="scheme">The scheme of the hop that failed.</param>
    /// <param name="ct">The caller's cancellation token.</param>
    private Exception FailureForCaller(Exception ex, string scheme, CancellationToken ct)
    {
        // First: a handler may report the caller's cancellation as a failure of its own.
        if (ct.IsCancellationRequested)
            return Cancelled(ex, ct);

        LogFailed(scheme, ex);
        if (ex is ObjectDisposedException && ContainerIsDisposed())
            return new ObjectDisposedException("The service container of the HTTP transport is disposed.", ex);

        var message = ex switch
        {
            // Not "nothing was sent": this send's own attempts may have opened the breaker.
            BrokenCircuitException => "The HTTP send failed: the circuit breaker is open after repeated failures. Try again later.",
            TimeoutRejectedException or OperationCanceledException => "The HTTP send failed: no answer arrived in time.",
            HttpRequestException http => $"The HTTP send failed ({http.HttpRequestError}). The inner exception says why.",
            _ => "The HTTP send failed. The inner exception says why.",
        };
        // Never a status, even when ex has one: HttpStatusCode is what the endpoint answered, and a
        // host's handler may report another server's answer that way.
        return new TransportException(message, ex, httpStatusCode: null, scheme: scheme);
    }

    /// <summary>The caller's cancellation, when something else reported it as a failure of its own.</summary>
    /// <param name="reported">What was reported.</param>
    /// <param name="ct">The caller's cancelled token.</param>
    private static OperationCanceledException Cancelled(Exception reported, CancellationToken ct) =>
        new("The HTTP send was cancelled.", reported, ct);

    /// <summary>
    /// Whether the container this transport comes from is disposed, asked of the container itself.
    /// <c>false</c> when it is not known: then a disposed object is a failed send like any other, so a
    /// loop that retries does not end over a fault that passes.
    /// </summary>
    private bool ContainerIsDisposed()
    {
        try
        {
            _container?.GetService(typeof(IServiceProvider));
            return false;
        }
        catch (Exception ex)
        {
            return ex is ObjectDisposedException;
        }
    }

    /// <summary>
    /// One Debug line for a send that failed without an HTTP answer: the scheme and the type of the
    /// original exception (what the caller gets has the same type for most of them), never the endpoint
    /// or a message. A throwing logging provider changes nothing.
    /// </summary>
    /// <param name="scheme">The scheme of the hop that failed.</param>
    /// <param name="original">The exception that ended the send.</param>
    private void LogFailed(string scheme, Exception original)
    {
        try
        {
            _logger.LogDebug("HttpDidCommTransport POST over {Scheme} failed: {ExceptionType}", scheme, original.GetType().Name);
        }
        catch
        {
            // Logging providers are host code; they must not change the send's outcome.
        }
    }

    /// <summary>
    /// The 2xx answer: one Debug line (a throwing logging provider changes nothing), then the
    /// in-band body when one was asked for (FR-RR-07), else accepted.
    /// </summary>
    /// <param name="response">The 2xx response.</param>
    /// <param name="status">Its status code.</param>
    /// <param name="uri">The URI that answered (only its scheme is logged).</param>
    /// <param name="request">The request.</param>
    /// <param name="ct">The caller's cancellation token.</param>
    private async Task<TransportResult> AcceptedAsync(HttpResponseMessage response, int status, Uri uri, TransportRequest request, CancellationToken ct)
    {
        // The scheme and the status only: an endpoint can be a host secret (a capability URL) or
        // name a recipient, so the URI never reaches a log line. Guarded: the request was
        // delivered, and a logging provider that throws (host code) must not turn that into a
        // failure, which a caller would retry and so deliver twice.
        try
        {
            _logger.LogDebug("HttpDidCommTransport POST over {Scheme} → {Status}", uri.Scheme, status);
        }
        catch
        {
            // Logging providers are host code; they must not change the send's outcome.
        }

        // FR-RR-07 (JC-3): the body is read only for a 200 with a DIDComm media type, and only when
        // the request carries a cap, which the facade sets only for a send that asked for a return
        // route. Otherwise the body is never touched.
        if (status == 200
            && request.MaxResponseBytes is int cap
            && TryDidCommMediaType(response.Content.Headers.ContentType?.MediaType, out var canonical))
        {
            return await ReadCappedAsync(response.Content, cap, canonical, ct).ConfigureAwait(false);
        }
        return new TransportResult(Accepted: true, HttpStatusCode: status);
    }

    /// <summary>The 16 KiB unit a body of unknown (or large declared) length is read in.</summary>
    private const int ChunkSize = 16 * 1024;

    /// <summary>
    /// The largest declared <c>Content-Length</c> read into a buffer of exactly that size before any
    /// body byte arrived (ADV-04). A larger declared length is read like a body of unknown length,
    /// into a buffer that grows only as data arrives, so a peer cannot make the client commit up to
    /// the cap by declaring a length it never sends.
    /// </summary>
    private const int ExactSizeThreshold = 64 * 1024;

    /// <summary>The largest wait a <see cref="CancellationTokenSource"/> accepts.</summary>
    private static readonly TimeSpan MaxWaitBudget = TimeSpan.FromMilliseconds(int.MaxValue);

    /// <summary>Why an in-band response body was discarded rather than returned (FR-RR-07).</summary>
    private enum DiscardReason
    {
        /// <summary>The body is longer than the request's cap.</summary>
        OverCap,

        /// <summary>The body did not arrive within <see cref="HttpTransportOptions.RequestTimeout"/>.</summary>
        ReadTimeout,

        /// <summary>
        /// Reading the body failed: a connection reset, a body shorter than its declared length, or
        /// any other fault of the response stream (a decompressing handler's corrupt data, for
        /// example).
        /// </summary>
        ReadFailed,
    }

    /// <summary>
    /// Read a <c>200</c> DIDComm response body of at most <paramref name="cap"/> bytes (FR-RR-07,
    /// JC-2). A declared <c>Content-Length</c> over the cap is discarded without reading a byte. A
    /// declared length of at most 64 KiB is read into a buffer of exactly that size. Any other body,
    /// of a larger declared length or of unknown length, is read in 16 KiB chunks into a buffer that
    /// grows only as data arrives (ADV-04): with a declared length, exactly that many bytes are read
    /// and fewer is a failed read; without one, reading stops as soon as the total exceeds the cap.
    /// So memory follows the bytes received, never the length a peer declares, and nothing scales
    /// with the body beyond the cap: peak memory is at most about twice the cap plus one chunk. The
    /// read is bounded by <see cref="HttpTransportOptions.RequestTimeout"/> (the resilience
    /// pipeline's timeout ends with the headers). A body that is over the cap, late (also when the
    /// stream then ends quietly, or completes) or unreadable (whatever the response stream throws)
    /// yields an accepted result with <see cref="TransportResult.ResponseDiscarded"/> and one Warning
    /// naming the reason and, for a failed read, the exception's type; the caller's own cancellation
    /// propagates.
    /// </summary>
    /// <param name="content">The response content.</param>
    /// <param name="cap">The most bytes to accept.</param>
    /// <param name="canonical">The canonical DIDComm media type the response matched.</param>
    /// <param name="ct">The caller's cancellation token.</param>
    private async Task<TransportResult> ReadCappedAsync(HttpContent content, int cap, string canonical, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(AsWaitBudget(_options.RequestTimeout));
        byte[]? chunk = null;
        try
        {
            // In here too: without a header, the content works its length out, and that is host code.
            var declared = content.Headers.ContentLength;
            if (declared > cap)
                return Discarded(DiscardReason.OverCap, cap, ct);
            if (declared == 0)
                return new TransportResult(Accepted: true, HttpStatusCode: 200);

            var stream = await content.ReadAsStreamAsync(budget.Token).ConfigureAwait(false);
            try
            {
                byte[] body;
                if (declared is long length && length <= ExactSizeThreshold)
                {
                    body = new byte[length];
                    var read = 0;
                    while (read < body.Length)
                    {
                        var n = await ReadAsync(body.AsMemory(read)).ConfigureAwait(false);
                        if (n == 0)
                            return Discarded(DiscardReason.ReadFailed, cap, ct);
                        read += n;
                    }
                }
                else
                {
                    // ADV-04: a large declared length commits nothing up front. With a declared
                    // length (at most the cap, checked above) exactly that many bytes are read, as
                    // on the exact-size path; without one, up to the cap plus one chunk.
                    var limit = declared ?? cap;
                    chunk = System.Buffers.ArrayPool<byte>.Shared.Rent(ChunkSize);
                    using var buffer = new MemoryStream();
                    long total = 0;
                    while (declared is null || total < limit)
                    {
                        var want = declared is null ? ChunkSize : (int)Math.Min(ChunkSize, limit - total);
                        var n = await ReadAsync(chunk.AsMemory(0, want)).ConfigureAwait(false);
                        if (n == 0)
                            break;
                        total += n;
                        if (total > cap)
                            return Discarded(DiscardReason.OverCap, cap, ct);
                        // Grow geometrically, but never past the declared length or the cap.
                        if (buffer.Capacity < total)
                            buffer.Capacity = (int)Math.Min(limit, Math.Max(total, 2L * buffer.Capacity));
                        buffer.Write(chunk, 0, n);
                    }
                    if (declared is long expected && total != expected)
                        return Discarded(DiscardReason.ReadFailed, cap, ct);
                    if (total == 0)
                        return new TransportResult(Accepted: true, HttpStatusCode: 200);
                    // When the buffer is exactly the body, hand it over instead of copying it: always
                    // so for a declared length, since growth is clamped to it.
                    body = buffer.Capacity == total ? buffer.GetBuffer() : buffer.ToArray();
                }

                return new TransportResult(Accepted: true, HttpStatusCode: 200)
                {
                    ResponsePayload = body,
                    ResponseMediaType = canonical,
                };
            }
            finally
            {
                try
                {
                    await stream.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                    // The stream can be host code. What was read, or why it was not, stands.
                }
            }

            // Every read of the body. A stream may say nothing about a cancelled read: it reports the end
            // of the body, or hands over the last bytes after all. So the tokens are asked before what it
            // returned is used, the caller's first.
            async ValueTask<int> ReadAsync(Memory<byte> into)
            {
                var n = await stream.ReadAsync(into, budget.Token).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                budget.Token.ThrowIfCancellationRequested();
                return n;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The caller's own cancellation is not a discard: it propagates, first.
            throw;
        }
        catch (Exception ex) when (ct.IsCancellationRequested)
        {
            // Decided by the token: a host's stream may report the cancellation as a failure of its own.
            throw Cancelled(ex, ct);
        }
        catch (OperationCanceledException)
        {
            return Discarded(DiscardReason.ReadTimeout, cap, ct);
        }
        catch (Exception ex)
        {
            // QA-F03: whatever else the response stream throws — an IOException or
            // HttpRequestException from the connection, an InvalidDataException from a GZip/Deflate
            // decompressing handler, an InvalidOperationException from Brotli — is an unreadable
            // body, never an exception escaping the transport. Logged by its type name only.
            return Discarded(DiscardReason.ReadFailed, cap, ct, ex.GetType().Name);
        }
        finally
        {
            if (chunk is not null)
                System.Buffers.ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    /// <summary>
    /// The accepted-but-discarded result, plus one Warning naming the reason, the limit and, for a
    /// failed read, the exception's type name only: never the URL, any body bytes, the exception's
    /// message or the exception object. A throwing logging provider changes nothing. Every discard
    /// comes through here, so the caller's token is asked here first: a send its caller gave up on is
    /// cancelled, whatever became of the body.
    /// </summary>
    /// <param name="reason">Why the body was discarded.</param>
    /// <param name="cap">The request's cap.</param>
    /// <param name="ct">The caller's cancellation token.</param>
    /// <param name="exceptionType">The type name of the exception that failed the read, if one did.</param>
    private TransportResult Discarded(DiscardReason reason, int cap, CancellationToken ct, string? exceptionType = null)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            if (exceptionType is null)
                _logger.LogWarning("HTTP 200 DIDComm response discarded: {Reason} (limit {MaxBytes} bytes, FR-RR-07).", reason.ToString(), cap);
            else
                _logger.LogWarning("HTTP 200 DIDComm response discarded: {Reason} ({ExceptionType}; limit {MaxBytes} bytes, FR-RR-07).", reason.ToString(), exceptionType, cap);
        }
        catch
        {
            // Logging providers are host code; they must not change the send's outcome.
        }
        return new TransportResult(Accepted: true, HttpStatusCode: 200) { ResponseDiscarded = true };
    }

    /// <summary>
    /// Match a response <c>Content-Type</c> media type (parameters already stripped) against the
    /// three DIDComm media types (FR-MSG-06 normalization); <paramref name="canonical"/> is the
    /// matching constant.
    /// </summary>
    /// <param name="mediaType">The response's media type, or <c>null</c>.</param>
    /// <param name="canonical">The matching canonical constant.</param>
    private static bool TryDidCommMediaType(string? mediaType, out string canonical)
    {
        foreach (var candidate in DidCommMediaTypes)
        {
            if (Messages.MediaTypes.Matches(mediaType, candidate))
            {
                canonical = candidate;
                return true;
            }
        }
        canonical = string.Empty;
        return false;
    }

    private static readonly string[] DidCommMediaTypes =
    {
        Messages.MediaTypes.Encrypted,
        Messages.MediaTypes.Signed,
        Messages.MediaTypes.Plaintext,
    };

    /// <summary>
    /// Clamp a configured timeout into a legal, finite <see cref="CancellationTokenSource.CancelAfter(TimeSpan)"/>
    /// value: below zero (including <see cref="Timeout.InfiniteTimeSpan"/>) maps to zero, above
    /// <see cref="int.MaxValue"/> ms to that maximum.
    /// </summary>
    /// <param name="value">The configured timeout.</param>
    private static TimeSpan AsWaitBudget(TimeSpan value) =>
        value < TimeSpan.Zero ? TimeSpan.Zero
        : value > MaxWaitBudget ? MaxWaitBudget
        : value;

    private static HttpRequestMessage BuildRequest(Uri uri, TransportRequest request)
    {
        var httpRequest = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            // ByteArrayContent is rewindable, so the Polly retry layer can replay it without
            // the caller re-reading the source stream.
            Content = new ByteArrayContent(request.Payload.ToArray()),
        };
        // FR-TRN-02: carry the IANA media type of the envelope on Content-Type.
        httpRequest.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(request.MediaType);
        return httpRequest;
    }
}
