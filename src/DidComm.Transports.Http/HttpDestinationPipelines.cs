using Polly;

namespace DidComm.Transports.Http;

/// <summary>
/// The resilience pipelines of one <see cref="HttpDidCommTransport"/>: one per destination, so that
/// each destination has its own circuit breaker (FR-TRN-08). A destination is an endpoint address:
/// scheme, host, port, path and query, as <see cref="HttpClient"/> requests it.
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
    private readonly object _gate = new();
    private readonly Dictionary<(string Scheme, string Host, int Port, string Target), Entry> _entries = new();
    private long _uses;

    /// <summary>Start with no destination remembered.</summary>
    /// <param name="build">Builds a new pipeline with its own breaker. Called under this type's lock, so it need not be thread-safe.</param>
    internal HttpDestinationPipelines(Func<ResiliencePipeline<HttpResponseMessage>> build)
    {
        ArgumentNullException.ThrowIfNull(build);
        _build = build;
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
    /// (<see cref="KeyOf"/>) gets a new pipeline each time: its sends are retried, and nothing is
    /// counted from one to the next.
    /// </summary>
    /// <param name="destination">The absolute URI a request is about to go to.</param>
    internal ResiliencePipeline<HttpResponseMessage> For(Uri destination)
    {
        var key = KeyOf(destination);
        lock (_gate)
        {
            if (key is not { } known)
                return _build();

            if (!_entries.TryGetValue(known, out var entry))
            {
                entry = new Entry(_build());
                if (_entries.Count >= MaxDestinations)
                    _entries.Remove(_entries.MinBy(static e => e.Value.LastUse).Key);
                _entries.Add(known, entry);
            }
            entry.LastUse = ++_uses;
            return entry.Pipeline;
        }
    }

    /// <summary>
    /// What a breaker may keep of an answer. Polly's breaker holds its last failed response, and a
    /// response holds its request (payload included) and every header. So a failed answer (400 or
    /// above) is disposed and replaced by one with only its status code and reason phrase, which is
    /// all the transport reads of it. Any other answer is returned as it is.
    /// </summary>
    /// <param name="answer">The client's answer. Call this inside the attempt, before the breaker sees it.</param>
    internal static HttpResponseMessage StatusOnly(HttpResponseMessage answer)
    {
        if ((int)answer.StatusCode < 400)
            return answer;
        using (answer)
            return new HttpResponseMessage(answer.StatusCode) { ReasonPhrase = answer.ReasonPhrase };
    }

    /// <summary>
    /// Scheme, host, port, path and query as <see cref="HttpClient"/> uses them. Two spellings share a
    /// key only when both lead the client to the same server, with the same <c>Host</c> header and
    /// request line. So a stranger can open the breaker of the exact address they name and of no other:
    /// not of another address on somebody else's server, and not of a plain host name through its form
    /// with a trailing dot, which the client sends as written. A rare spelling that is not recognised as
    /// another (an IPv6 zone, for example) gets a breaker of its own, which blocks nobody.
    /// </summary>
    /// <param name="destination">The absolute URI.</param>
    /// <returns>The key, or <c>null</c> for a host or a path and query that is too long, or a host without an ASCII form.</returns>
    private static (string Scheme, string Host, int Port, string Target)? KeyOf(Uri destination)
    {
        string host;
        try
        {
            host = destination.IdnHost;
        }
        catch (UriFormatException)
        {
            return null;
        }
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
