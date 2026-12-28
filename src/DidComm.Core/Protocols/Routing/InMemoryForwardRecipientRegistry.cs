using System.Collections.Concurrent;
using DidComm.Consistency;

namespace DidComm.Protocols.Routing;

/// <summary>
/// Process-local <see cref="IForwardRecipientRegistry"/>: the host registers the DIDs it mediates
/// for (sample 04's recipient directory; FR-ROUTE-11). Starts empty — until something is
/// registered, every forward is dropped.
/// </summary>
/// <remarks>
/// Entries are stored by the canonical form of their DID (PRD §4.3), so registering a DID URL
/// registers its bare DID, and either spelling of a did:peer DID (a did:peer:2 and its did:peer:3,
/// the long and the short form of a did:peer:4) registers, finds and removes one recipient. A lookup
/// converts the value it is given, then makes a single ordinal hash probe; neither costs more or
/// less when the DID is present — the FR-ROUTE-11 "constant-work" lookup. Thread-safe; a singleton.
/// </remarks>
public sealed class InMemoryForwardRecipientRegistry : IForwardRecipientRegistry
{
    private readonly ConcurrentDictionary<string, byte> _recipients = new(StringComparer.Ordinal);

    /// <summary>Register a recipient. A DID URL is reduced to its DID subject; re-registration, by either spelling, is a no-op.</summary>
    /// <param name="didOrDidUrl">The recipient's DID or a DID URL under it.</param>
    /// <exception cref="ArgumentException">When <paramref name="didOrDidUrl"/> is not a DID or DID URL, or is a did:peer:4 long form whose hash does not match its document (the value is not echoed).</exception>
    public void Register(string didOrDidUrl)
    {
        ArgumentNullException.ThrowIfNull(didOrDidUrl);
        var subject = CanonicalDid.Of(didOrDidUrl)
            ?? throw new ArgumentException("The value is not a DID or DID URL, or it is a long-form peer DID whose hash does not match its document.", nameof(didOrDidUrl));
        _recipients.TryAdd(subject, 0);
    }

    /// <summary>Remove a recipient. Returns <c>false</c> when it was not registered or the value is not a DID or DID URL.</summary>
    /// <param name="didOrDidUrl">The recipient's DID or a DID URL under it.</param>
    public bool Unregister(string didOrDidUrl)
    {
        var subject = CanonicalDid.Of(didOrDidUrl);
        return subject is not null && _recipients.TryRemove(subject, out _);
    }

    /// <summary>The number of registered recipients.</summary>
    public int Count => _recipients.Count;

    /// <inheritdoc />
    public ValueTask<bool> IsRegisteredAsync(string recipientDid, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(recipientDid);
        return new ValueTask<bool>(CanonicalDid.OfSubject(recipientDid) is { } did && _recipients.ContainsKey(did));
    }
}
