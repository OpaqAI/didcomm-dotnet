namespace DidComm.Mediator.Coordination;

/// <summary>
/// One change to the recipient DIDs registered under a grant, as
/// <see cref="IMediationStore.UpdateRecipientsAsync"/> gets it: the DID in the form a store compares,
/// and as the peer wrote it.
/// </summary>
public sealed record RecipientChange
{
    /// <summary>Create a change for <paramref name="did"/>, in either spelling of a did:peer DID.</summary>
    /// <param name="did">The recipient DID: a bare DID (no path, query or fragment) of at most 2048 characters.</param>
    /// <param name="action">What to do with it.</param>
    /// <exception cref="ArgumentNullException"><paramref name="did"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="action"/> is neither <see cref="RecipientUpdateAction.Add"/> nor <see cref="RecipientUpdateAction.Remove"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="did"/> is not a bare DID, or is a did:peer:4 long form whose hash does not match its document. The value is not quoted.</exception>
    public RecipientChange(string did, RecipientUpdateAction action)
        : this(Canonical(did), did, action)
    {
    }

    private RecipientChange(string recipientDid, string sentAs, RecipientUpdateAction action)
    {
        // A store has two things to do with a change. A third value must not reach one that takes
        // "not a removal" for an add.
        if (action is not (RecipientUpdateAction.Add or RecipientUpdateAction.Remove))
            throw new ArgumentOutOfRangeException(nameof(action), "The action must be Add or Remove.");
        RecipientDid = recipientDid;
        SentAs = sentAs;
        Action = action;
    }

    /// <summary>
    /// The DID in its canonical form (<see cref="RecipientDids.Canonicalize"/>): what a store keys the
    /// registration by, compares and keeps unique. For a did:peer:2 this is its did:peer:3, for a
    /// did:peer:4 its short form.
    /// </summary>
    public string RecipientDid { get; }

    /// <summary>
    /// The DID as the peer wrote it: what a store keeps next to <see cref="RecipientDid"/>, only to
    /// list it (<see cref="IMediationStore.ListRecipientsAsync"/>).
    /// </summary>
    public string SentAs { get; }

    /// <summary>What to do with the DID.</summary>
    public RecipientUpdateAction Action { get; }

    /// <summary>The change an update asks for, or <c>null</c> when its DID is not one a recipient can have.</summary>
    internal static RecipientChange? TryCreate(RecipientUpdate update)
        => RecipientDids.OfBareDid(update.RecipientDid) is { } recipientDid
            ? new RecipientChange(recipientDid, update.RecipientDid, update.Action)
            : null;

    private static string Canonical(string did)
    {
        ArgumentNullException.ThrowIfNull(did);
        return RecipientDids.OfBareDid(did)
            ?? throw new ArgumentException("The value must be a bare DID (no path, query or fragment) of at most 2048 characters; a did:peer:4 long form must carry the hash of its document.", nameof(did));
    }
}
