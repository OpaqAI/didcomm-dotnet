using DidComm.Consistency;

namespace DidComm.Mediator.Coordination;

/// <summary>
/// Compares recipient DIDs the way the mediator does (PRD §4.3). did:peer gives one recipient two
/// spellings, and anyone who has the long one can compute the other: a did:peer:2 and its did:peer:3,
/// and the long and the short form of a did:peer:4. Host code that compares recipient DIDs with a
/// list or a table of its own converts both sides with <see cref="Canonicalize"/> first; compared as
/// plain strings, a deny-list misses the other spelling and an allow-list refuses it.
/// </summary>
/// <remarks>
/// For recipient DIDs: the DIDs a peer registers, and a forward's <c>next</c>. The DID a peer
/// authenticated with (<c>peerDid</c>, <c>grantPeerDid</c>) is compared exactly as it is.
/// </remarks>
public static class RecipientDids
{
    /// <summary>
    /// The canonical form of the DID in <paramref name="didOrDidUrl"/>: the did:peer:3 of a
    /// did:peer:2, the short form of a did:peer:4 long form, and any other DID unchanged. Converting
    /// the result again changes nothing.
    /// </summary>
    /// <param name="didOrDidUrl">A DID, or a DID URL, which counts as its DID.</param>
    /// <returns>
    /// The canonical form, or <c>null</c> when the value is not a DID or DID URL, is longer than 4096
    /// characters (the bound of a DID URL; the mediator refuses a bare DID above 2048), or is a
    /// did:peer:4 long form whose hash is not the hash of its document. Treat
    /// <c>null</c> as "no recipient": refuse it, and never compare two <c>null</c>s as equal.
    /// </returns>
    /// <remarks>
    /// It computes at most one hash and resolves nothing: a result does not say that the DID exists or
    /// that anyone controls it. Keep the DID as it was given wherever you resolve it or show it: the
    /// library's default resolver can't resolve a did:peer:3 or a short did:peer:4.
    /// </remarks>
    public static string? Canonicalize(string didOrDidUrl) => CanonicalDid.Of(didOrDidUrl);

    /// <summary>
    /// The canonical form of a value that must be a bare DID (FR-MED-05), or <c>null</c> when it is
    /// not one or has no canonical form: the two are refused alike. The length bound of
    /// <see cref="BareDid.IsBareDid"/> comes first, so an over-long value is neither parsed nor hashed.
    /// </summary>
    /// <param name="value">A value from a request.</param>
    internal static string? OfBareDid(string? value)
        => BareDid.IsBareDid(value) ? CanonicalDid.OfSubject(value!) : null;
}
