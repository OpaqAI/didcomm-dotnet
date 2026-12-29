using Polly;

namespace DidComm.Transports.Http;

/// <summary>
/// The resilience pipelines of one <see cref="HttpDidCommTransport"/>: one per destination, so that
/// each destination has its own circuit breaker (FR-TRN-08). A destination is an endpoint address:
/// scheme, host, port, path and query.
/// </summary>
/// <remarks>
/// <para>
/// Destinations come from DID documents and redirects, so strangers choose them. Two bounds keep
/// what they can make this host remember small: at most <see cref="MaxDestinations"/> destinations
/// are kept, the least recently used forgotten first, and a breaker keeps only the status of a
/// failed answer (<see cref="StatusOnly"/>).
/// </para>
/// <para>
/// Forgetting a destination closes its breaker early; it never blocks a send. Open breakers are not
/// spared, or a stranger could fill the table with dead hosts. A send in flight finishes on the
/// pipeline it holds.
/// </para>
/// </remarks>
internal sealed class HttpDestinationPipelines
{
    /// <summary>The most destinations remembered at once.</summary>
    internal const int MaxDestinations = 256;

    /// <summary>The longest host name DNS allows. A longer one is never remembered.</summary>
    private const int MaxHostLength = 255;

    /// <summary>The longest path and query that is remembered: they are a stranger's text.</summary>
    private const int MaxTargetLength = 2048;

    private readonly Func<ResiliencePipeline<HttpResponseMessage>> _build;
    private readonly ResiliencePipeline<HttpResponseMessage> _withoutBreaker;
    private readonly object _gate = new();
    private readonly Dictionary<(string Scheme, string Host, int Port, string Target), Entry> _entries = new();
    private long _uses;

    /// <summary>Start with no destination remembered.</summary>
    /// <param name="build">Builds a new pipeline with its own breaker. Called under this type's lock, so it need not be thread-safe.</param>
    /// <param name="withoutBreaker">Retry and timeout only, which hold no state: shared by every destination that is not remembered.</param>
    internal HttpDestinationPipelines(
        Func<ResiliencePipeline<HttpResponseMessage>> build,
        ResiliencePipeline<HttpResponseMessage> withoutBreaker)
    {
        ArgumentNullException.ThrowIfNull(build);
        ArgumentNullException.ThrowIfNull(withoutBreaker);
        _build = build;
        _withoutBreaker = withoutBreaker;
    }

    /// <summary>How many destinations are remembered now.</summary>
    internal int Count
    {
        get
        {
            lock (_gate)
                return _entries.Count;
        }
    }

    /// <summary>
    /// The pipeline of <paramref name="destination"/>. A destination that cannot be remembered
    /// (<see cref="KeyOf"/>) has no breaker: every attempt at it is made, within one send and from one
    /// send to the next.
    /// </summary>
    /// <param name="destination">The absolute URI a request is about to go to.</param>
    internal ResiliencePipeline<HttpResponseMessage> For(Uri destination)
    {
        if (KeyOf(destination) is not { } key)
            return _withoutBreaker;
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var entry))
            {
                entry = new Entry(_build());
                if (_entries.Count >= MaxDestinations)
                    _entries.Remove(_entries.MinBy(static e => e.Value.LastUse).Key);
                _entries.Add(key, entry);
            }
            entry.LastUse = ++_uses;
            return entry.Pipeline;
        }
    }

    /// <summary>
    /// What a breaker may keep of an answer. Polly's breaker holds its last failed response, and a
    /// response holds its request (payload included) and every header. So a failed answer (400 or
    /// above) is disposed and replaced by one with only its status code and reason phrase, which is
    /// all the transport reads of it. Any other answer is returned as it is. Never throws: the retry and
    /// the breaker judge the status the server sent, also when disposing its answer fails.
    /// </summary>
    /// <param name="answer">The client's answer. Call this inside the attempt, before the breaker sees it.</param>
    internal static HttpResponseMessage StatusOnly(HttpResponseMessage answer)
    {
        if ((int)answer.StatusCode < 400)
            return answer;
        var status = new HttpResponseMessage(answer.StatusCode) { ReasonPhrase = answer.ReasonPhrase };
        answer.DisposeQuietly();
        return status;
    }

    /// <summary>
    /// Scheme, host, port, path and query as <see cref="Uri"/> writes them. Two spellings share a key
    /// only when they are the same request to the client: same route, same server, same <c>Host</c>
    /// header, same request line. So a stranger can open the breaker of the exact address they name and
    /// of no other.
    /// </summary>
    /// <remarks>
    /// <see cref="Uri.DnsSafeHost"/> is the host the caller wrote, in lower case, and it keeps an IPv6
    /// zone (<see cref="Uri.Host"/> drops it, and two zones are two networks). It is not the ASCII form
    /// the client connects to: a proxy's bypass list is matched against the host as written, so
    /// <c>bücher.example</c> may go through the proxy while <c>xn--bcher-kva.example</c> goes direct,
    /// and the one must not block the other. Another spelling of a host gets a breaker of its own,
    /// which blocks nobody. So does a trailing dot, which the client sends in the <c>Host</c> header.
    /// </remarks>
    /// <param name="destination">The absolute URI.</param>
    /// <returns>The key, or <c>null</c> when the host, or the path and query, is too long to remember.</returns>
    private static (string Scheme, string Host, int Port, string Target)? KeyOf(Uri destination)
    {
        var host = destination.DnsSafeHost;
        var target = destination.PathAndQuery;
        return host.Length > MaxHostLength || target.Length > MaxTargetLength
            ? null
            : (destination.Scheme, host, destination.Port, target);
    }

    private sealed class Entry(ResiliencePipeline<HttpResponseMessage> pipeline)
    {
        public ResiliencePipeline<HttpResponseMessage> Pipeline { get; } = pipeline;

        /// <summary>The table's use counter at this entry's last use. Read and written under the lock.</summary>
        public long LastUse { get; set; }
    }
}
