using DidComm.Protocols;

namespace DidComm.Mediator.Coordination;

/// <summary>The answer to a <c>mediate-request</c>.</summary>
/// <remarks><see cref="Deny"/> is the zero value, so a decision nobody set denies.</remarks>
public enum MediationDecision
{
    /// <summary>Answer <c>mediate-deny</c>; nothing is stored.</summary>
    Deny = 0,

    /// <summary>Record a grant and answer <c>mediate-grant</c>.</summary>
    Grant = 1,
}

/// <summary>
/// The host's say in who gets mediation and which DIDs they may register (FR-MED-05, D5). Register
/// an implementation before <c>AddCoordinateMediation()</c>; the default,
/// <see cref="DefaultMediationPolicy"/>, grants everyone and allows every registration.
/// </summary>
/// <remarks>
/// <para>
/// <strong>What the policy does not decide.</strong> That a DID belongs to one grant only is the
/// store's rule, enforced atomically (<see cref="IMediationStore"/>); a policy cannot relax it. The
/// policy is an extra gate in front: an allow-list, a rate limit, a paid plan, or proof that the
/// peer controls the DID it registers (the protocol asks for none, so the first peer to register a
/// DID gets it).
/// </para>
/// <para>
/// <strong>Who is asking.</strong> <c>peerDid</c> is always the DID subject of the authcrypt
/// sender key, never the plaintext <c>from</c>. Requests without an authcrypt layer never reach the
/// policy. An implementation is a singleton and MUST be thread-safe. If it throws, nothing is
/// granted or registered (a <c>mediate-request</c> gets no reply, a <c>recipient-update</c> entry
/// gets <c>server_error</c>) and only the exception's type name is logged.
/// </para>
/// <para>
/// <strong>Rules about a recipient DID.</strong> <see cref="MayRegisterAsync"/> gets the DID as the
/// peer wrote it, so that a proof of control can resolve it. did:peer gives one recipient two
/// spellings (a did:peer:2 and its did:peer:3, the long and the short form of a did:peer:4), and
/// the peer chooses which one it sends. An allow-list or a deny-list converts both its entries and
/// the DID asked about with <see cref="RecipientDids.Canonicalize"/> before it compares them;
/// compared as plain strings, a deny-list lets the other spelling past, and whoever registers the
/// other spelling holds the DID itself: a rule that keeps a DID for one peer then locks that peer out.
/// </para>
/// <para>
/// <strong>The short spelling needs no knowledge of the DID's document.</strong> It is a hash that
/// travels in key ids, and it is enough to register a DID that nobody holds yet. The default resolver
/// can't resolve it, so nobody can prove control of it either. A policy that demands proof refuses it
/// and asks for the long spelling.
/// </para>
/// </remarks>
public interface IMediationPolicy
{
    /// <summary>
    /// Decide a <c>mediate-request</c> from a peer that holds no grant. A peer that already holds
    /// one is answered with that grant again and the policy is not asked.
    /// </summary>
    /// <param name="peerDid">The requester's DID subject.</param>
    /// <param name="context">The dispatch context of the request (envelope metadata, options, session).</param>
    /// <param name="ct">Cancellation token.</param>
    ValueTask<MediationDecision> OnMediateRequestAsync(string peerDid, ProtocolContext context, CancellationToken ct);

    /// <summary>
    /// Whether <paramref name="peerDid"/> may register <paramref name="recipientDid"/> (an
    /// <c>add</c>). Asked once per entry, only for a peer that holds a grant and only for a bare DID
    /// that is not one of the mediator's own; <c>false</c> answers <c>client_error</c>. Removals are
    /// not asked about.
    /// </summary>
    /// <param name="peerDid">The DID subject of the peer that holds the grant.</param>
    /// <param name="recipientDid">The bare DID it wants forwards accepted for, as it wrote it. Convert it with <see cref="RecipientDids.Canonicalize"/> before you compare it with a list.</param>
    /// <param name="context">The dispatch context of the request.</param>
    /// <param name="ct">Cancellation token.</param>
    ValueTask<bool> MayRegisterAsync(string peerDid, string recipientDid, ProtocolContext context, CancellationToken ct);
}

/// <summary>
/// The default <see cref="IMediationPolicy"/>: grant every authenticated peer and allow every
/// registration the store accepts. Right for a closed deployment or a sample; a mediator open to
/// the public should replace it (see <see cref="InMemoryMediationStore"/> on what an unlimited
/// policy lets strangers fill).
/// </summary>
public sealed class DefaultMediationPolicy : IMediationPolicy
{
    /// <inheritdoc />
    public ValueTask<MediationDecision> OnMediateRequestAsync(string peerDid, ProtocolContext context, CancellationToken ct)
        => new(MediationDecision.Grant);

    /// <inheritdoc />
    public ValueTask<bool> MayRegisterAsync(string peerDid, string recipientDid, ProtocolContext context, CancellationToken ct)
        => new(true);
}
