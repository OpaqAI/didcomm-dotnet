using System.Collections.Concurrent;
using DidComm.InteropTests.AspNetCore;
using DidComm.Mediator.Coordination;
using DidComm.Mediator.Pickup;
using DidComm.Samples.Shared;
using DidComm.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using NetDid.Core;
using NetDid.Core.Model;
using NetDid.Core.Serialization;

namespace DidComm.InteropTests.Mediator;

/// <summary>The parties of the #126 tests: a DID that can be used in either of its spellings.</summary>
internal static class SpellingPeers
{
    /// <summary>The DID in one spelling, with its private keys under that spelling.</summary>
    public static PeerIdentity Identity(this TwoSpellings did, bool useLong)
        => useLong ? new PeerIdentity(did.Long, did.LongKeys) : new PeerIdentity(did.Short, did.ShortKeys);

    /// <summary>A party that uses the DID in one spelling. Its resolver knows both spellings of <paramref name="known"/>.</summary>
    public static TestPeer Peer(this TwoSpellings did, bool useLong, params string[] known)
        => TestPeer.Create(did.Identity(useLong), known.Length == 0 ? null : BothSpellingsResolver.Install(known));
}

/// <summary>
/// A host's own resolver that also resolves the short spelling of a did:peer DID, which the default
/// one can't: it answers from the long spelling, once it was told it or has resolved it (so the hash
/// of a did:peer:4 was checked).
/// </summary>
internal sealed class BothSpellingsResolver(IDidResolver inner, IEnumerable<string> known) : IDidResolver
{
    private readonly ConcurrentDictionary<string, string> _longByShort =
        new(known.Select(did => KeyValuePair.Create(TwoSpellings.ShortOf(did), did)), StringComparer.Ordinal);

    /// <summary>Put this resolver around the registered one.</summary>
    public static Action<IServiceCollection> Install(params string[] known) => services =>
    {
        var registered = services.Last(d => d.ServiceType == typeof(IDidResolver));
        services.Remove(registered);
        services.AddSingleton<IDidResolver>(sp => new BothSpellingsResolver(
            (IDidResolver)(registered.ImplementationInstance
                ?? registered.ImplementationFactory?.Invoke(sp)
                ?? ActivatorUtilities.CreateInstance(sp, registered.ImplementationType!)),
            known));
    };

    public bool CanResolve(string did) => inner.CanResolve(did);

    public async Task<DidResolutionResult> ResolveAsync(string did, DidResolutionOptions? options = null, CancellationToken ct = default)
    {
        if (!_longByShort.TryGetValue(did, out var longForm))
        {
            var result = await inner.ResolveAsync(did, options, ct);
            if (result.DidDocument is not null && (did.StartsWith("did:peer:2", StringComparison.Ordinal) || did.StartsWith("did:peer:4", StringComparison.Ordinal)))
                _longByShort[TwoSpellings.ShortOf(did)] = did;
            return result;
        }
        var full = await inner.ResolveAsync(longForm, options, ct);
        var renamed = DidDocumentSerializer.Serialize(full.DidDocument!).Replace(longForm, did, StringComparison.Ordinal);
        return full with { DidDocument = DidDocumentSerializer.Deserialize(renamed) };
    }
}

/// <summary>
/// A host's mediation store that does what the contract asks for and no more, as a table does: it
/// compares the strings it is given and parses nothing. A recipient DID that is not in its canonical
/// form is therefore found nowhere. Records every DID it was handed.
/// </summary>
internal sealed class TableMediationStore : IMediationStore
{
    private readonly InMemoryMediationStore _rows = new(new CoordinateMediationOptions());

    public ConcurrentQueue<string> RecipientDids { get; } = new();
    public ConcurrentQueue<string> PeerDids { get; } = new();

    public int GrantCount => _rows.GrantCount;

    public ValueTask<MediationGrant?> GetGrantAsync(string peerDid, CancellationToken ct)
    {
        PeerDids.Enqueue(peerDid);
        return _rows.GetGrantAsync(peerDid, ct);
    }

    public ValueTask<MediationGrant?> GrantAsync(MediationGrant grant, CancellationToken ct)
    {
        PeerDids.Enqueue(grant.PeerDid);
        return _rows.GrantAsync(grant, ct);
    }

    public ValueTask<bool> RevokeAsync(string peerDid, CancellationToken ct)
    {
        PeerDids.Enqueue(peerDid);
        return _rows.RevokeAsync(peerDid, ct);
    }

    public ValueTask<IReadOnlyList<RecipientStoreOutcome>> UpdateRecipientsAsync(string peerDid, IReadOnlyList<RecipientChange> updates, CancellationToken ct)
    {
        PeerDids.Enqueue(peerDid);
        foreach (var update in updates)
            RecipientDids.Enqueue(update.RecipientDid);
        return _rows.UpdateRecipientsAsync(peerDid, updates, ct);
    }

    public ValueTask<RecipientPage> ListRecipientsAsync(string peerDid, int offset, int limit, CancellationToken ct)
    {
        PeerDids.Enqueue(peerDid);
        return _rows.ListRecipientsAsync(peerDid, offset, limit, ct);
    }

    public ValueTask<MediationGrant?> FindGrantByRecipientDidAsync(string recipientDid, CancellationToken ct)
    {
        RecipientDids.Enqueue(recipientDid);
        return IsCanonical(recipientDid) ? _rows.FindGrantByRecipientDidAsync(recipientDid, ct) : new ValueTask<MediationGrant?>((MediationGrant?)null);
    }

    /// <summary>Whether a table that was only ever given canonical forms can hold this value.</summary>
    internal static bool IsCanonical(string recipientDid)
        => !recipientDid.StartsWith("did:peer:2", StringComparison.Ordinal)
           && !(recipientDid.StartsWith("did:peer:4", StringComparison.Ordinal) && recipientDid.IndexOf(':', "did:peer:4".Length) >= 0);
}

/// <summary>The message store counterpart of <see cref="TableMediationStore"/>.</summary>
internal sealed class TableMessageStore : IMessageStore
{
    private readonly InMemoryMessageStore _rows = new();

    public ConcurrentQueue<string> RecipientDids { get; } = new();
    public ConcurrentQueue<string> PeerDids { get; } = new();

    public int MessageCount => _rows.MessageCount;

    public ValueTask<EnqueueOutcome> EnqueueAsync(QueuedMessage message, MessageLease? lease, DateTimeOffset now, CancellationToken ct)
    {
        Saw(message.GrantPeerDid, message.RecipientDid);
        return _rows.EnqueueAsync(message, lease, now, ct);
    }

    public ValueTask<IReadOnlyList<QueuedMessage>> LeaseAsync(MessageLeaseRequest request, CancellationToken ct)
    {
        Saw(request.GrantPeerDid, request.RecipientDid);
        return NoRowFor(request.RecipientDid) ? new ValueTask<IReadOnlyList<QueuedMessage>>([]) : _rows.LeaseAsync(request, ct);
    }

    public ValueTask<QueueStatus> GetStatusAsync(string grantPeerDid, string? recipientDid, DateTimeOffset now, CancellationToken ct)
    {
        Saw(grantPeerDid, recipientDid);
        return NoRowFor(recipientDid) ? new ValueTask<QueueStatus>(QueueStatus.Empty) : _rows.GetStatusAsync(grantPeerDid, recipientDid, now, ct);
    }

    public ValueTask<int> PurgeRecipientAsync(string grantPeerDid, string recipientDid, CancellationToken ct)
    {
        Saw(grantPeerDid, recipientDid);
        return NoRowFor(recipientDid) ? new ValueTask<int>(0) : _rows.PurgeRecipientAsync(grantPeerDid, recipientDid, ct);
    }

    public ValueTask<int> AcknowledgeAsync(string grantPeerDid, IReadOnlyList<string> messageIds, CancellationToken ct)
    {
        Saw(grantPeerDid);
        return _rows.AcknowledgeAsync(grantPeerDid, messageIds, ct);
    }

    public ValueTask<int> ReleaseAsync(string grantPeerDid, IReadOnlyList<string> messageIds, string leaseId, CancellationToken ct)
    {
        Saw(grantPeerDid);
        return _rows.ReleaseAsync(grantPeerDid, messageIds, leaseId, ct);
    }

    public ValueTask<int> ReturnUnsentAsync(string grantPeerDid, IReadOnlyList<string> messageIds, string leaseId, CancellationToken ct)
    {
        Saw(grantPeerDid);
        return _rows.ReturnUnsentAsync(grantPeerDid, messageIds, leaseId, ct);
    }

    public ValueTask<int> PassOverAsync(string grantPeerDid, IReadOnlyList<string> messageIds, string leaseId, DateTimeOffset until, CancellationToken ct)
    {
        Saw(grantPeerDid);
        return _rows.PassOverAsync(grantPeerDid, messageIds, leaseId, until, ct);
    }

    public ValueTask<int> PurgeGrantAsync(string grantPeerDid, CancellationToken ct)
    {
        Saw(grantPeerDid);
        return _rows.PurgeGrantAsync(grantPeerDid, ct);
    }

    public ValueTask<int> ReleaseLeasesAsync(string leaseOwner, CancellationToken ct) => _rows.ReleaseLeasesAsync(leaseOwner, ct);

    public ValueTask<int> PurgeExpiredAsync(DateTimeOffset now, CancellationToken ct) => _rows.PurgeExpiredAsync(now, ct);

    private static bool NoRowFor(string? recipientDid) => recipientDid is not null && !TableMediationStore.IsCanonical(recipientDid);

    private void Saw(string peerDid, string? recipientDid = null)
    {
        PeerDids.Enqueue(peerDid);
        if (recipientDid is not null)
            RecipientDids.Enqueue(recipientDid);
    }
}
