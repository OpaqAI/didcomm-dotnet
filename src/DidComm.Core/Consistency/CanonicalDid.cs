using System.Security.Cryptography;
using System.Text;
using NetCid;

namespace DidComm.Consistency;

/// <summary>
/// The one spelling by which recipient DIDs are compared (PRD §4.3). did:peer gives one party two:
/// a did:peer:2 and its did:peer:3, and the long and the short form of a did:peer:4. The short one
/// is a hash of the long one, so anyone who knows the long one can write the other. Compared as
/// strings they are two recipients, and a stranger could register the second.
/// </summary>
/// <remarks>
/// For recipient DIDs only: a registered DID, a forward's <c>next</c>, a pickup filter. The DID that
/// authenticated a request is proven by a key, so nobody else can use its other spelling; it stays
/// the exact string (<see cref="DidSubject"/>). Nothing here resolves a DID or says that one exists.
/// </remarks>
internal static class CanonicalDid
{
    private const string Peer2 = "did:peer:2";
    private const string Peer3 = "did:peer:3";
    private const string Peer4 = "did:peer:4";

    /// <summary>
    /// The canonical form of the DID in <paramref name="didOrDidUrl"/>, or <c>null</c> when the value
    /// is not a DID or DID URL (<see cref="DidSubject.DidSubjectOf"/>) or its DID has none
    /// (<see cref="OfSubject"/>).
    /// </summary>
    /// <param name="didOrDidUrl">A DID, DID URL, or any other string.</param>
    public static string? Of(string? didOrDidUrl)
        => DidSubject.DidSubjectOf(didOrDidUrl) is { } subject ? OfSubject(subject) : null;

    /// <summary>
    /// The canonical form of a DID, without parsing it: the did:peer:3 of a did:peer:2, the short form
    /// of a did:peer:4 long form, and any other DID itself, so applying it twice changes nothing.
    /// <c>null</c> for a long form whose hash is not the hash of its document, which nobody can resolve
    /// (did:peer, "Resolving a DID", long form, step 2) and which must never stand for the DID whose
    /// hash it carries; and for a value longer than <see cref="IdentifierLimits.MaxKeyIdLength"/>.
    /// </summary>
    /// <remarks>
    /// At most one SHA-256 over the value, after the length bound (FR-API-09): the work depends on the
    /// value alone, never on whether anyone registered it (FR-ROUTE-11).
    /// </remarks>
    /// <param name="did">A DID subject (no path, query or fragment).</param>
    public static string? OfSubject(string did)
    {
        if (did.Length > IdentifierLimits.MaxKeyIdLength)
            return null;

        // did:peer, "Method 3": the hash of the did:peer:2 without its prefix, as a multihash. (One
        // step there says "SHA-256 hash"; the example, which this follows, says "multi-hash".)
        if (did.StartsWith(Peer2 + ".", StringComparison.Ordinal))
            return Peer3 + HashOf(did.AsSpan(Peer2.Length));

        if (!did.StartsWith(Peer4, StringComparison.Ordinal))
            return did;
        var end = did.IndexOf(':', Peer4.Length);
        if (end < 0)
            return did; // a short form
        var hash = did.AsSpan(Peer4.Length, end - Peer4.Length);
        return hash.SequenceEqual(HashOf(did.AsSpan(end + 1))) ? did[..end] : null;
    }

    /// <summary>
    /// Whether two DIDs or DID URLs name one recipient. <c>false</c> when either has no canonical form.
    /// </summary>
    /// <param name="left">First DID or DID URL.</param>
    /// <param name="right">Second DID or DID URL.</param>
    public static bool Same(string? left, string? right)
        => Of(left) is { } l && string.Equals(l, Of(right), StringComparison.Ordinal);

    /// <summary>
    /// <see cref="OfSubject"/> for an argument that must have one: the in-memory stores accept every
    /// spelling of a recipient DID.
    /// </summary>
    /// <param name="recipientDid">A bare DID.</param>
    /// <param name="parameter">The caller's parameter name.</param>
    /// <exception cref="ArgumentNullException"><paramref name="recipientDid"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">It has no canonical form. The value is not quoted.</exception>
    public static string Require(string? recipientDid, string parameter)
    {
        ArgumentNullException.ThrowIfNull(recipientDid, parameter);
        return OfSubject(recipientDid)
            ?? throw new ArgumentException("The recipient DID has no canonical form: it is a did:peer:4 long form whose hash is not the hash of its document, or it is too long.", parameter);
    }

    // SHA2-256 multihash, multibase base58btc: how did:peer writes both hashes.
    private static string HashOf(ReadOnlySpan<char> text)
    {
        var bytes = new byte[Encoding.UTF8.GetByteCount(text)];
        Encoding.UTF8.GetBytes(text, bytes);
        return Multihash.EncodeBase58Btc(MultihashCode.Sha2_256, SHA256.HashData(bytes), includeMultibasePrefix: true);
    }
}
