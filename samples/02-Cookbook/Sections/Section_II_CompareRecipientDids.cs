using System.Data;
using System.Globalization;
using DidComm.Extensions.DependencyInjection;
using DidComm.Mediator.Client;
using DidComm.Mediator.Coordination;
using DidComm.Protocols;
using DidComm.Protocols.Routing;
using DidComm.Samples.Shared;
using DidComm.TestSupport;
using DidComm.Transports.Http;
using Microsoft.Extensions.DependencyInjection;
using NetCrypto;
using NetDid.Core;

namespace DidComm.Samples.Cookbook.Sections;

/// <summary>
/// For a mediator that keeps its own list or its own table of recipient DIDs. A <c>did:peer</c> DID can
/// be written in two ways that name the same person, and whoever knows the long one can work out the
/// short one. Compared as plain text they look like two people: a deny-list misses the other way of
/// writing it, an allow-list refuses it, and a table lets a stranger register it. So convert both
/// sides with <see cref="RecipientDids.Canonicalize"/> before you compare them.
/// </summary>
/// <remarks>
/// <para>
/// The two pairs: a <c>did:peer:2</c> and the <c>did:peer:3</c> computed from it, and the long and the
/// short form of a <c>did:peer:4</c>. <c>Canonicalize</c> gives the short one of each pair, and any
/// other DID unchanged.
/// </para>
/// <para>
/// The section runs a mediator on 127.0.0.1 with an <see cref="IMediationPolicy"/> that has an
/// allow-list and a deny-list of recipient DIDs, and an <see cref="IMediationStore"/> over a table with
/// a unique column. The table is a <see cref="DataTable"/>, so nothing needs installing; the columns
/// and the rules are the same in a database.
/// </para>
/// <para>
/// This is about recipient DIDs: the ones a wallet registers so that others can write to it. The DID
/// a wallet signs in with (<c>peerDid</c>) is proven by a key, so nobody else can use its other
/// spelling: compare that one as it is.
/// </para>
/// <para>Maps to PRD §14.2 task <strong>II</strong> (§4.3, FR-MED-05, FR-MED-08).</para>
/// </remarks>
public static class Section_II_CompareRecipientDids
{
    /// <summary>Run this section against the shared <see cref="CookbookContext"/>.</summary>
    /// <param name="ctx">The shared cookbook context.</param>
    public static async Task RunAsync(CookbookContext ctx)
    {
        var narrator = ctx.Narrator;
        narrator.Section("II", "Compare recipient DIDs in your own policy and store");

        // 1. One recipient, two spellings.
        narrator.Step("Bob publishes a did:peer:2. Anyone who has it can compute the did:peer:3 that names him too.");
        var published = (await MintAsync(ctx)).Did;
        var otherSpelling = RecipientDids.Canonicalize(published)!;
        narrator.Value("Published", Trunc(published));
        narrator.Value("RecipientDids.Canonicalize(published)", otherSpelling);
        narrator.Value("Canonicalize of the other spelling gives the same", RecipientDids.Canonicalize(otherSpelling) == otherSpelling);
        narrator.Value("Canonicalize of one of its key ids gives the same", RecipientDids.Canonicalize(published + "#key-1") == otherSpelling);
        // A long did:peer:4 carries the hash of its own document. One whose hash is wrong names nobody.
        narrator.Value("Canonicalize of a did:peer:4 with a wrong hash", RecipientDids.Canonicalize("did:peer:4zQmWrongHash:zDocument") ?? "<null> (nobody: refuse it)");

        // 2. The mediator, with a policy and a store of its own. Both go in before AddMediator().
        narrator.Step("The operator's lists are written with did:peer:2 DIDs. Bob's old DID is on the allow-list and, since he lost that phone, on the deny-list.");
        var lostPhone = (await MintAsync(ctx)).Did;
        var policy = new RecipientListPolicy(allowed: [published, lostPhone], denied: [lostPhone]);
        var store = new DataTableMediationStore();
        await using var mediator = await CookbookMediatorHost.StartAsync(ctx, services => services
            .AddSingleton<IMediationPolicy>(policy)
            .AddSingleton<IMediationStore>(store));

        await using var wallet = BuildWallet(ctx);
        var mediation = wallet.GetRequiredService<MediationClient>();
        foreach (var peer in new[] { ctx.Bob.Did, ctx.Alice.Did })
        {
            _ = await mediation.RequestMediationAsync(mediator.Did, peer)
                ?? throw new InvalidOperationException("The mediator refused to mediate (mediate-deny).");
        }

        async Task<RecipientUpdateOutcome> UpdateAsync(string peer, string did, RecipientUpdateAction action)
            => (await mediation.UpdateRecipientsAsync(mediator.Did, peer, [new RecipientUpdate(did, action)]))[0].Result;

        // 2a. The policy. Each list matches whichever spelling the wallet sends.
        narrator.Step("The policy: both lists match either spelling.");
        narrator.Value("[bob] add his DID as published", await UpdateAsync(ctx.Bob.Did, published, RecipientUpdateAction.Add));
        narrator.Value("[bob] add its other spelling (allowed, and already his)", await UpdateAsync(ctx.Bob.Did, otherSpelling, RecipientUpdateAction.Add));
        var lostPhoneOther = RecipientDids.Canonicalize(lostPhone)!;
        narrator.Value("[bob] add the lost phone's DID in the spelling the deny-list does not use", await UpdateAsync(ctx.Bob.Did, lostPhoneOther, RecipientUpdateAction.Add));
        narrator.Value("A deny-list compared as plain text would have found it", new[] { lostPhone }.Contains(lostPhoneOther));
        narrator.Value("[bob] add a DID that is on neither list", await UpdateAsync(ctx.Bob.Did, ctx.Bob.Did, RecipientUpdateAction.Add));

        // 2b. The store. Its unique column holds the converted DID, so the second spelling is the same row.
        narrator.Step("The store: a unique column over the converted DID, and next to it the DID as it was sent.");
        narrator.Value("[alice] add the other spelling of Bob's DID (the lists allow it, the unique column does not)", await UpdateAsync(ctx.Alice.Did, otherSpelling, RecipientUpdateAction.Add));
        foreach (var row in store.Registrations())
        {
            narrator.Value("Row: RecipientDid (unique)", row.RecipientDid);
            narrator.Value("Row: SentAs", Trunc(row.SentAs));
            narrator.Value("Row: PeerDid is Bob", row.PeerDid == ctx.Bob.Did);
        }
        var listed = await mediation.QueryRecipientsAsync(mediator.Did, ctx.Bob.Did);
        narrator.Value("[bob] his list shows the DID as he sent it", listed.Dids.Single() == published);

        // The mediator asks this registry whether it relays for the DID a message names.
        var registry = mediator.Services.GetRequiredService<IForwardRecipientRegistry>();
        narrator.Value("The mediator relays for the published spelling", await registry.IsRegisteredAsync(published, CancellationToken.None));
        narrator.Value("The mediator relays for the other spelling", await registry.IsRegisteredAsync(otherSpelling, CancellationToken.None));
        narrator.Value("[bob] remove by the other spelling", await UpdateAsync(ctx.Bob.Did, otherSpelling, RecipientUpdateAction.Remove));
        narrator.Value("Rows left", store.Registrations().Count);

        narrator.Note("Convert both sides: the entries of your list or table, and the DID you are asked about. The mediator converts what it gives a store; it gives a policy the DID as the wallet sent it, so that the policy can also resolve it.");
        narrator.Note("Convert only to compare. Resolve, show and send the DID as it was given: the default resolver cannot resolve a did:peer:3 or a short did:peer:4.");
    }

    /// <summary>
    /// Decides which recipient DIDs may be registered, by an allow-list and a deny-list that the
    /// operator writes in either spelling. The deny-list wins.
    /// </summary>
    /// <param name="allowed">The DIDs that may be registered.</param>
    /// <param name="denied">The DIDs that may not, even when they are allowed.</param>
    private sealed class RecipientListPolicy(IEnumerable<string> allowed, IEnumerable<string> denied) : IMediationPolicy
    {
        private readonly string[] _allowed = allowed.Select(Canonical).ToArray();
        private readonly string[] _denied = denied.Select(Canonical).ToArray();

        // Who may use this mediator at all is another question: section FF has an allow-list for that.
        public ValueTask<MediationDecision> OnMediateRequestAsync(string peerDid, ProtocolContext context, CancellationToken ct)
            => new(MediationDecision.Grant);

        public ValueTask<bool> MayRegisterAsync(string peerDid, string recipientDid, ProtocolContext context, CancellationToken ct)
        {
            // Null means the value names nobody. Refuse it, and never compare it with a list.
            if (RecipientDids.Canonicalize(recipientDid) is not { } asked)
                return new(false);

            var isAllowed = Contains(_allowed, asked);
            var isDenied = Contains(_denied, asked);
            return new(isAllowed & !isDenied);
        }

        // The whole list every time: a match does not end the search, so every call makes the same
        // number of comparisons.
        private static bool Contains(string[] list, string asked)
        {
            var found = false;
            foreach (var entry in list)
                found |= string.Equals(entry, asked, StringComparison.Ordinal);
            return found;
        }

        // A list entry that names nobody is a typing mistake: say so at start-up.
        private static string Canonical(string entry)
            => RecipientDids.Canonicalize(entry) ?? throw new ArgumentException("A list entry is not a usable DID.", nameof(entry));
    }

    /// <summary>
    /// Grants and registrations in two tables, as a database would hold them. The unique column decides
    /// who owns a recipient DID; the store only compares, it never converts or parses a DID.
    /// </summary>
    /// <remarks>
    /// DIDs are case-sensitive, so the tables are too. Many databases compare text without regard to case
    /// unless told otherwise: give these columns a case-sensitive (binary) collation.
    /// </remarks>
    private sealed class DataTableMediationStore : IMediationStore
    {
        private const int MaxGrants = 100;
        private const int MaxRecipientsPerGrant = 16; // with MaxGrants, this bounds the recipients table too

        private readonly Lock _gate = new(); // a DataTable is not thread-safe; a database has transactions
        private readonly DataTable _grants = new("Grants") { CaseSensitive = true, Locale = CultureInfo.InvariantCulture };
        private readonly DataTable _recipients = new("Recipients") { CaseSensitive = true, Locale = CultureInfo.InvariantCulture };

        public DataTableMediationStore()
        {
            _grants.Columns.Add("PeerDid", typeof(string));
            _grants.Columns.Add("Grant", typeof(MediationGrant)); // a database stores its fields
            _grants.PrimaryKey = [_grants.Columns["PeerDid"]!];

            _recipients.Columns.Add(new DataColumn("Id", typeof(long)) { AutoIncrement = true }); // the order of registration
            _recipients.Columns.Add("RecipientDid", typeof(string));
            _recipients.Columns.Add("SentAs", typeof(string));
            _recipients.Columns.Add("PeerDid", typeof(string));
            _recipients.Constraints.Add(new UniqueConstraint("OneGrantPerRecipient", _recipients.Columns["RecipientDid"]!, isPrimaryKey: true));
        }

        /// <summary>The rows of the recipients table, for the section to print.</summary>
        public IReadOnlyList<(string RecipientDid, string SentAs, string PeerDid)> Registrations()
        {
            lock (_gate)
                return _recipients.Rows.Cast<DataRow>().Select(r => (Text(r, "RecipientDid"), Text(r, "SentAs"), Text(r, "PeerDid"))).ToList();
        }

        public ValueTask<MediationGrant?> GetGrantAsync(string peerDid, CancellationToken ct)
        {
            lock (_gate)
                return new(GrantOf(peerDid));
        }

        public ValueTask<MediationGrant?> GrantAsync(MediationGrant grant, CancellationToken ct)
        {
            lock (_gate)
            {
                if (GrantOf(grant.PeerDid) is { } existing)
                    return new(existing);
                if (_grants.Rows.Count >= MaxGrants)
                    return new((MediationGrant?)null);
                _grants.Rows.Add(grant.PeerDid, grant);
                return new(grant);
            }
        }

        public ValueTask<bool> RevokeAsync(string peerDid, CancellationToken ct)
        {
            lock (_gate)
            {
                if (_grants.Rows.Find(peerDid) is not { } grant)
                    return new(false);
                _grants.Rows.Remove(grant);
                foreach (var row in RecipientsOf(peerDid).ToList())
                    _recipients.Rows.Remove(row);
                return new(true);
            }
        }

        public ValueTask<IReadOnlyList<RecipientStoreOutcome>> UpdateRecipientsAsync(string peerDid, IReadOnlyList<RecipientChange> updates, CancellationToken ct)
        {
            lock (_gate)
            {
                var hasGrant = GrantOf(peerDid) is not null;
                return new(updates.Select(change =>
                    !hasGrant ? RecipientStoreOutcome.NoGrant
                    : change.Action == RecipientUpdateAction.Remove ? Remove(peerDid, change)
                    : Add(peerDid, change)).ToArray());
            }
        }

        public ValueTask<RecipientPage> ListRecipientsAsync(string peerDid, int offset, int limit, CancellationToken ct)
        {
            lock (_gate)
            {
                // SentAs is stored for this: a wallet sees its DIDs as it wrote them.
                var sentAs = RecipientsOf(peerDid).OrderBy(r => (long)r["Id"]).Select(r => Text(r, "SentAs")).ToList();
                return new(new RecipientPage(sentAs.Skip(offset).Take(limit).ToList(), sentAs.Count));
            }
        }

        public ValueTask<MediationGrant?> FindGrantByRecipientDidAsync(string recipientDid, CancellationToken ct)
        {
            lock (_gate)
            {
                // Runs for every message to relay. It makes two lookups whether or not the DID is
                // registered. That fixes the number of lookups, not the time they take: a miss reads no
                // row. Whether a sender could tell the two apart by time is something only a measurement
                // of your own store can answer. In SQL: one join.
                var peerDid = _recipients.Rows.Find(recipientDid) is { } row ? Text(row, "PeerDid") : string.Empty;
                return new(GrantOf(peerDid));
            }
        }

        private RecipientStoreOutcome Add(string peerDid, RecipientChange change)
        {
            if (RecipientsOf(peerDid).Count() >= MaxRecipientsPerGrant && _recipients.Rows.Find(change.RecipientDid) is null)
                return RecipientStoreOutcome.GrantLimitReached;
            try
            {
                _recipients.Rows.Add(null, change.RecipientDid, change.SentAs, peerDid);
                return RecipientStoreOutcome.Added;
            }
            catch (ConstraintException)
            {
                // The unique column refused a second row for this recipient. Whose is the first?
                return Text(_recipients.Rows.Find(change.RecipientDid)!, "PeerDid") == peerDid
                    ? RecipientStoreOutcome.AlreadyRegistered
                    : RecipientStoreOutcome.OwnedByAnotherGrant;
            }
        }

        private RecipientStoreOutcome Remove(string peerDid, RecipientChange change)
        {
            // Someone else's DID and one nobody has get the same answer.
            if (_recipients.Rows.Find(change.RecipientDid) is not { } row || Text(row, "PeerDid") != peerDid)
                return RecipientStoreOutcome.NotRegistered;
            _recipients.Rows.Remove(row);
            return RecipientStoreOutcome.Removed;
        }

        private MediationGrant? GrantOf(string peerDid) => _grants.Rows.Find(peerDid)?["Grant"] as MediationGrant;

        private IEnumerable<DataRow> RecipientsOf(string peerDid)
            => _recipients.Rows.Cast<DataRow>().Where(r => Text(r, "PeerDid") == peerDid);

        private static string Text(DataRow row, string column) => (string)row[column];
    }

    // One wallet container with Bob's and Alice's keys, to keep the section short.
    private static ServiceProvider BuildWallet(CookbookContext ctx)
    {
        var services = new ServiceCollection();
        services.AddDidComm(b => b
            .UseNetDidResolver()
            .UseSecretsResolver(new InMemorySecretsResolver(ctx.Bob.Privates.Concat(ctx.Alice.Privates)))
            .UseHttpTransport(o => o.AllowedSchemes = ["http", "https"]) // loopback demo; production stays https
            .Configure(o => o.OutboundEndpointPolicy.AllowedHosts.Add("127.0.0.1"))
            .AddMediatorClient());
        return services.BuildServiceProvider();
    }

    private static Task<PeerIdentity> MintAsync(CookbookContext ctx)
        => PeerIdentityFactory.CreateAsync(
            ctx.ServiceProvider.GetRequiredService<IDidManager>(),
            ctx.ServiceProvider.GetRequiredService<IKeyGenerator>(),
            ctx.ServiceProvider.GetRequiredService<ICryptoProvider>());

    private static string Trunc(string value) => value.Length <= 56 ? value : value[..55] + "…";
}
