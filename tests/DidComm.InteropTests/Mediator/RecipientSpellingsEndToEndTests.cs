using System.Collections.Concurrent;
using System.Net;
using System.Text;
using AwesomeAssertions;
using DidComm.InteropTests.AspNetCore;
using DidComm.InteropTests.Mediator.Client;
using DidComm.Jose;
using DidComm.Mediator;
using DidComm.Mediator.Coordination;
using DidComm.Mediator.Pickup;
using DidComm.Mediator.Pipeline;
using DidComm.Messages;
using DidComm.Protocols;
using DidComm.Protocols.Routing;
using DidComm.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DidComm.InteropTests.Mediator;

/// <summary>
/// #126 end to end: a did:peer DID has two spellings (a did:peer:2 and its did:peer:3, the long and
/// the short form of a did:peer:4), and anyone who knows the long one can compute the short one. The
/// mediator treats them as one recipient, and only as a recipient: the DID a peer authenticates with
/// stays the exact string. Real <c>AddMediator()</c> + <c>MapDidCommMediator()</c> over the test network.
/// </summary>
public sealed class RecipientSpellingsEndToEndTests
{
    // ---- a forward's next ---------------------------------------------------------------------

    [Theory]
    [InlineData(2, true)]
    [InlineData(2, false)]
    [InlineData(4, true)]
    [InlineData(4, false)]
    public async Task A_forward_to_the_other_spelling_is_queued_for_the_peer_that_registered_the_did(int numalgo, bool registeredLong)
    {
        // Over stores that compare the strings they are given, as a table does.
        await using var mediator = await MediatorTestServer.StartAsync(o => o.ConfigureServices = s =>
        {
            s.AddSingleton<IMediationStore>(new TableMediationStore());
            s.AddSingleton<IMessageStore>(new TableMessageStore());
        });
        var bob = await mediator.NewPeerAsync();
        var contact = await TwoSpellings.MintAsync(numalgo);
        await mediator.EnrolAsync(bob, registeredLong ? contact.Long : contact.Short);
        var alice = await mediator.NewSenderAsync();

        await ForwardNoteAsync(mediator, alice, contact, next: registeredLong ? contact.Short : contact.Long);

        mediator.Outcomes.Should().Equal(ForwardOutcomes.Queued);
        var delivered = (await mediator.FetchAsync(bob)).Should().ContainSingle().Subject;
        await using var wallet = contact.Peer(useLong: true);
        (await MediatorRecipient.UnpackFromSenderAsync(wallet, delivered.Payload, alice)).Message.From.Should().Be(alice.Did);
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(2, false)]
    [InlineData(4, true)]
    [InlineData(4, false)]
    public async Task A_forward_the_mediator_must_open_itself_is_opened_whichever_spelling_of_its_did_next_names(int numalgo, bool nextLong)
    {
        // What a re-wrapping mediator sends on: a forward to this mediator, with a forward for Bob inside.
        var own = await TwoSpellings.MintAsync(numalgo, "http://mediator.test/");
        await using var mediator = await MediatorTestServer.StartAsync(o => o.Identity = own.Identity(useLong: true));
        var bob = await mediator.NewPeerAsync();
        await mediator.EnrolAsync(bob);
        var alice = await mediator.NewSenderAsync();
        var inner = await alice.AuthcryptAsync(alice.Note(bob.Did), bob.Did);
        var (forBob, _) = await alice.ForwardAsync(mediator.Did, bob.Did, inner);

        var (packed, _) = await alice.ForwardAsync(mediator.Did, nextLong ? own.Long : own.Short, forBob);
        (await mediator.PostAsync(packed)).Status.Should().Be(HttpStatusCode.Accepted);
        await mediator.FlushAsync();

        mediator.Outcomes.Should().Equal(ForwardOutcomes.Queued);
        (await mediator.FetchAsync(bob)).Should().ContainSingle();
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(2, false)]
    [InlineData(4, true)]
    [InlineData(4, false)]
    public async Task A_layer_rewrapped_for_a_wallet_is_opened_whichever_spelling_of_its_did_next_names(int numalgo, bool nextLong)
    {
        await using var mediator = await MediatorTestServer.StartAsync();
        await using var harness = await MediatorClientHarness.CreateAsync(mediator);
        var account = await harness.NewPeerAsync();
        var contact = await TwoSpellings.MintAsync(numalgo);
        harness.Hold(mediator.Own(contact.Peer(useLong: true)));
        await mediator.EnrolAsync(account, contact.Long);
        var alice = await mediator.NewSenderAsync();
        var note = alice.Note(contact.Long);
        var inner = await alice.AuthcryptAsync(note, contact.Long);
        var (layer, _) = await alice.ForwardAsync(contact.Long, nextLong ? contact.Long : contact.Short, inner);
        var (packed, _) = await alice.ForwardAsync(mediator.Did, contact.Long, layer);
        (await mediator.PostAsync(packed)).Status.Should().Be(HttpStatusCode.Accepted);
        await mediator.FlushAsync();

        var batch = await harness.Pickup.FetchAsync(mediator.Did, account.Did, 10);

        var item = batch.Items.Should().ContainSingle().Subject;
        item.Error.Should().BeNull();
        item.Unpacked!.Message.Id.Should().Be(note.Id, "the layer was peeled and Alice's message opened");
    }

    // The documented limit of re-wrapping (FR-ROUTE-06): the mediator encrypts the fresh layer to the
    // keys of next, so it has to resolve next, and the default resolver can't resolve a short spelling.
    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task A_mediator_that_rewraps_relays_to_the_short_spelling_only_when_its_resolver_knows_it(int numalgo)
    {
        var contact = await TwoSpellings.MintAsync(numalgo);

        foreach (var knowsBoth in new[] { false, true })
        {
            await using var mediator = await MediatorTestServer.StartAsync(o =>
            {
                o.Mediator = m => m.RewrapMode = RewrapMode.ReanoncryptToNext;
                if (knowsBoth)
                    o.PostConfigureServices = BothSpellingsResolver.Install(contact.Long);
            });
            var bob = await mediator.NewPeerAsync();
            await mediator.EnrolAsync(bob, contact.Long);
            var alice = await mediator.NewSenderAsync();

            await ForwardNoteAsync(mediator, alice, contact, next: contact.Short);
            await ForwardNoteAsync(mediator, alice, contact, next: contact.Long);

            mediator.Outcomes.Should().Equal(knowsBoth ? ForwardOutcomes.Queued : ForwardOutcomes.DroppedUnknown, ForwardOutcomes.Queued);
            (await mediator.FetchAsync(bob)).Should().HaveCount(knowsBoth ? 2 : 1);
        }
    }

    // ---- the peer's own DID stays the exact string ----------------------------------------------

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task A_peer_enrolled_by_its_long_spelling_is_pushed_live_what_is_sent_to_either(int numalgo)
    {
        await using var mediator = await MediatorTestServer.StartAsync();
        var did = await TwoSpellings.MintAsync(numalgo);
        var bob = mediator.Own(did.Peer(useLong: true));
        await mediator.EnrolAsync(bob);
        using var socket = await mediator.ConnectAsync();
        await MediatorDeliveryModesQaTests.GoLiveAsync(mediator, socket, bob, waitForLiveOnWakeUp: true);
        var alice = await mediator.NewSenderAsync();

        foreach (var next in new[] { did.Long, did.Short })
        {
            var note = await ForwardNoteAsync(mediator, alice, did, next);

            var pushed = (await mediator.ReceiveOverSocketAsync(socket, bob)).Delivery(null).Should().ContainSingle().Subject;
            (await MediatorRecipient.UnpackFromSenderAsync(bob, pushed.Payload, alice)).Message.Id.Should().Be(note.Id);
            (await MediatorDeliveryModesQaTests.AckOverSocketAsync(mediator, socket, bob, pushed.Id)).MessageCount.Should().Be(0);
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task A_direct_push_finds_the_endpoint_its_host_registered_for_the_did_the_peer_enrolled_with(int numalgo)
    {
        await using var world = await DirectPushWorld.StartAsync();
        var did = await TwoSpellings.MintAsync(numalgo);
        var bob = world.Mediator.Own(did.Peer(useLong: true));
        await world.Mediator.EnrolAsync(bob);
        var endpoint = world.Inbox["/bob"];
        world.Endpoints.Set(did.Long, endpoint.Endpoint);
        var alice = await world.Mediator.NewSenderAsync();

        var note = await ForwardNoteAsync(world.Mediator, alice, did, next: did.Short);
        await world.OutcomesAsync(PushOutcomes.PushedDirect, 1);

        (await MediatorRecipient.UnpackFromSenderAsync(bob, endpoint.Bodies.Should().ContainSingle().Subject, alice)).Message.Id.Should().Be(note.Id);
    }

    // ---- the documented limit: a peer that changes its spelling is another peer (FR-MED-05) ------

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task With_the_default_resolver_a_peer_cannot_authenticate_by_its_short_spelling_and_nothing_changes(int numalgo)
    {
        await using var mediator = await MediatorTestServer.StartAsync();
        var did = await TwoSpellings.MintAsync(numalgo);
        var byLong = mediator.Own(did.Peer(useLong: true));
        var byShort = mediator.Own(did.Peer(useLong: false, known: did.Long));
        await mediator.EnrolAsync(byLong);
        await ForwardNoteAsync(mediator, await mediator.NewSenderAsync(), did, next: did.Long);
        var store = (InMemoryMediationStore)mediator.Mediation;

        foreach (var request in new[]
        {
            CoordinateMediation.CreateMediateRequest(did.Short, mediator.Did),
            CoordinateMediation.CreateRecipientQuery(did.Short, mediator.Did),
            CoordinateMediation.CreateRecipientUpdate(did.Short, mediator.Did, new[] { new RecipientUpdate(did.Long, RecipientUpdateAction.Remove) }),
            MessagePickup.CreateStatusRequest(did.Short, mediator.Did),
            MessagePickup.CreateDeliveryRequest(did.Short, mediator.Did, 10),
        })
        {
            var packed = await mediator.AuthcryptAsync(byShort, mediator.Prepare(request));
            (await mediator.PostAsync(packed)).Status.Should().Be(HttpStatusCode.BadRequest, request.Type);
        }

        store.GrantCount.Should().Be(1);
        store.RecipientCount.Should().Be(1);
        (await mediator.StatusAsync(byLong)).MessageCount.Should().Be(1);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task With_a_resolver_that_knows_both_spellings_the_short_one_is_another_peer_and_nothing_is_lost(int numalgo)
    {
        await using var mediator = await MediatorTestServer.StartAsync(o => o.PostConfigureServices = BothSpellingsResolver.Install());
        var did = await TwoSpellings.MintAsync(numalgo);
        var byLong = mediator.Own(did.Peer(useLong: true));
        var byShort = mediator.Own(did.Peer(useLong: false, known: did.Long));
        await mediator.EnrolAsync(byLong);
        await ForwardNoteAsync(mediator, await mediator.NewSenderAsync(), did, next: did.Long);
        var store = (InMemoryMediationStore)mediator.Mediation;

        var query = await mediator.AskAsync(byShort, CoordinateMediation.CreateRecipientQuery(did.Short, mediator.Did));
        CoordinateMediation.TryParseRecipient(query.Message, out var listed, out _).Should().BeTrue();
        listed.Should().BeEmpty();
        (await mediator.StatusAsync(byShort)).MessageCount.Should().Be(0);
        (await mediator.StatusAsync(byShort, did.Long)).MessageCount.Should().Be(0);
        (await mediator.FetchAsync(byShort)).Should().BeEmpty();
        (await UpdateAsync(mediator, byShort, did.Long, RecipientUpdateAction.Remove)).Should().Be(RecipientUpdateOutcome.ClientError);

        await mediator.RequestMediationAsync(byShort);
        store.GrantCount.Should().Be(2, "a second, separate grant");
        (await UpdateAsync(mediator, byShort, did.Short, RecipientUpdateAction.Add)).Should().Be(RecipientUpdateOutcome.ClientError, "the first grant holds that DID");

        store.RecipientCount.Should().Be(1);
        (await mediator.StatusAsync(byLong)).MessageCount.Should().Be(1, "the message still waits for the DID that enrolled");
        (await mediator.FetchAsync(byLong)).Should().ContainSingle();
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task A_socket_opened_by_the_long_spelling_carries_no_answer_for_the_short_one(int numalgo)
    {
        await using var mediator = await MediatorTestServer.StartAsync(o => o.PostConfigureServices = BothSpellingsResolver.Install());
        var did = await TwoSpellings.MintAsync(numalgo);
        var byLong = mediator.Own(did.Peer(useLong: true));
        var byShort = mediator.Own(did.Peer(useLong: false, known: did.Long));
        var store = (InMemoryMediationStore)mediator.Mediation;
        using var socket = await mediator.ConnectAsync();
        CoordinateMediation.TryParseGrant((await mediator.AskOverSocketAsync(socket, byLong, CoordinateMediation.CreateMediateRequest(did.Long, mediator.Did))).Message, out _).Should().BeTrue();

        await ReturnRouteTestHost.SendAsync(socket, await mediator.AuthcryptAsync(byShort, mediator.Prepare(CoordinateMediation.CreateMediateRequest(did.Short, mediator.Did))));
        // The endpoint handles a socket's messages one after another, so an answer to the request
        // above would come before the answer to this one.
        var status = MessagePickup.CreateStatusRequest(did.Long, mediator.Did);
        (await mediator.AskOverSocketAsync(socket, byLong, status)).Status(status.Id).MessageCount.Should().Be(0);

        store.GrantCount.Should().Be(2, "the request itself was served");
    }

    // ---- what host code gets --------------------------------------------------------------------

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task Over_every_request_the_stores_get_canonical_recipients_and_exact_peers_and_other_host_code_gets_the_did_as_sent(int numalgo)
    {
        var mediation = new TableMediationStore();
        var messages = new TableMessageStore();
        var policy = new RecordingPolicy();
        var routingKeys = new RecordingRoutingKeys();
        var directory = new RecordingDirectory();
        await using var mediator = await MediatorTestServer.StartAsync(o =>
        {
            o.Mediator = m => m.DirectPush = true;
            o.ConfigureServices = s =>
            {
                s.AddSingleton<IMediationStore>(mediation);
                s.AddSingleton<IMessageStore>(messages);
                s.AddSingleton<IMediationPolicy>(policy);
                s.AddSingleton<IRecipientRoutingKeyProvider>(routingKeys);
                s.AddSingleton<IRecipientEndpointDirectory>(directory);
            };
        });
        var did = await TwoSpellings.MintAsync(numalgo);
        var bob = mediator.Own(did.Peer(useLong: true));
        var first = await TwoSpellings.MintAsync(numalgo);
        var second = await TwoSpellings.MintAsync(numalgo);
        var alice = await mediator.NewSenderAsync();
        string b = bob.Did, m = mediator.Did;

        // Coordinate Mediation 3.0 and 2.0: enrol, add, list.
        await mediator.RequestMediationAsync(bob);
        await SendAsync(CoordinateMediation20.CreateMediateRequest(b, m), CoordinateMediation20.MediateGrantType);
        (await UpdateAsync(mediator, bob, first.Long, RecipientUpdateAction.Add)).Should().Be(RecipientUpdateOutcome.Success);
        (await Update20Async(second.Short, RecipientUpdateAction.Add)).Should().Be(RecipientUpdateOutcome.Success);
        await SendAsync(CoordinateMediation.CreateRecipientQuery(b, m), CoordinateMediation.RecipientType);
        await SendAsync(CoordinateMediation20.CreateKeylistQuery(b, m), CoordinateMediation20.KeylistType);

        // Forwards to every spelling; the direct push asks the host's directory, which knows no endpoint.
        var nexts = new[] { first.Short, first.Long, second.Long, second.Short };
        foreach (var next in nexts)
            await ForwardNoteAsync(mediator, alice, next == first.Short || next == first.Long ? first : second, next);
        mediator.Outcomes.Should().Equal(Enumerable.Repeat(ForwardOutcomes.Queued, nexts.Length));
        await mediator.PushesIdleAsync();

        // Message Pickup 3.0 and 4.0: status, delivery and acknowledgement, unfiltered and by either spelling.
        foreach (var (filter, count) in new (string?, int)[] { (null, 4), (first.Long, 2), (first.Short, 2), (second.Long, 2), (second.Short, 2) })
        {
            (await mediator.StatusAsync(bob, filter)).MessageCount.Should().Be(count);
            MessagePickup40.TryParseStatus(await SendAsync(MessagePickup40.CreateStatusRequest(b, m, filter), MessagePickup40.StatusType), out var status40).Should().BeTrue();
            status40!.MessageCount.Should().Be(count);
        }
        MessagePickup.TryParseDelivery(await SendAsync(MessagePickup.CreateDeliveryRequest(b, m, 10, first.Long), MessagePickup.DeliveryType), out var delivered, out _).Should().BeTrue();
        delivered.Should().HaveCount(2);
        await SendAsync(MessagePickup.CreateMessagesReceived(b, m, delivered!.Select(d => d.Id).ToArray()), MessagePickup.StatusType);
        MessagePickup40.TryParseDelivery(await SendAsync(MessagePickup40.CreateDeliveryRequest(b, m, 1, second.Long), MessagePickup40.DeliveryType), out var delivered40, out _).Should().BeTrue();
        await mediator.PostAsync(await mediator.AuthcryptAsync(bob, mediator.Prepare(MessagePickup40.CreateMessagesReceived(b, m, delivered40!.Select(d => d.Id).ToArray()))));
        (await mediator.StatusAsync(bob)).MessageCount.Should().Be(1);

        // A live push.
        using (var socket = await mediator.ConnectAsync())
        {
            await MediatorDeliveryModesQaTests.GoLiveAsync(mediator, socket, bob, waitForLiveOnWakeUp: true);
            await ForwardNoteAsync(mediator, alice, first, first.Short);
            var pushed = (await mediator.ReceiveOverSocketAsync(socket, bob)).Delivery(null).Should().ContainSingle().Subject;
            await MediatorDeliveryModesQaTests.AckOverSocketAsync(mediator, socket, bob, pushed.Id);
        }

        // Removals, each by the spelling that was not registered: what still waits is dropped.
        (await UpdateAsync(mediator, bob, first.Short, RecipientUpdateAction.Remove)).Should().Be(RecipientUpdateOutcome.Success);
        (await Update20Async(second.Long, RecipientUpdateAction.Remove)).Should().Be(RecipientUpdateOutcome.Success);
        (await mediator.FetchAsync(bob)).Should().BeEmpty();
        messages.MessageCount.Should().Be(0);
        (await mediator.Queue.RevokeAndPurgeAsync(b)).Revoked.Should().BeTrue();

        mediation.RecipientDids.Should().OnlyContain(d => d == first.Short || d == second.Short);
        messages.RecipientDids.Should().OnlyContain(d => d == first.Short || d == second.Short);
        mediation.PeerDids.Should().NotBeEmpty().And.OnlyContain(d => d == did.Long);
        messages.PeerDids.Should().NotBeEmpty().And.OnlyContain(d => d == did.Long);
        directory.Asked.Should().NotBeEmpty().And.OnlyContain(d => d == did.Long);
        policy.Registrations.Should().Equal((did.Long, first.Long), (did.Long, second.Short));
        routingKeys.Asked.Should().Equal(nexts.Append(first.Short));

        async Task<Message> SendAsync(Message request, string answerType)
        {
            var answer = (await mediator.AskAsync(bob, request)).Message;
            answer.Type.Should().Be(answerType);
            return answer;
        }

        async Task<RecipientUpdateOutcome> Update20Async(string recipient, RecipientUpdateAction action)
        {
            var answer = await SendAsync(CoordinateMediation20.CreateKeylistUpdate(b, m, new[] { new RecipientUpdate(recipient, action) }), CoordinateMediation20.KeylistUpdateResponseType);
            CoordinateMediation20.TryParseKeylistUpdateResponse(answer, out var results).Should().BeTrue();
            return results!.Should().ContainSingle().Subject.Result;
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task A_hosts_own_recipient_registry_gets_next_as_the_sender_spelled_it(int numalgo)
    {
        var contact = await TwoSpellings.MintAsync(numalgo);
        var registry = new RecordingRegistry(RecipientDids.Canonicalize(contact.Long)!);
        await using var mediator = await MediatorTestServer.StartAsync(o =>
        {
            o.Mediator = m => m.CoordinateMediation.UseAsForwardRecipientRegistry = false;
            o.ConfigureServices = s => s.AddSingleton<IForwardRecipientRegistry>(registry);
        });
        var bob = await mediator.NewPeerAsync();
        await mediator.EnrolAsync(bob, contact.Long);
        var alice = await mediator.NewSenderAsync();

        foreach (var next in new[] { contact.Long, contact.Short })
            await ForwardNoteAsync(mediator, alice, contact, next);

        registry.Asked.Should().Equal(contact.Long, contact.Short);
        mediator.Outcomes.Should().Equal(ForwardOutcomes.Queued, ForwardOutcomes.Queued);
    }

    /// <summary>A store that compares as text finds nothing for a did:peer DID that was not converted, not even in the spelling it was registered in.</summary>
    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task A_hosts_own_recipient_registry_that_asks_the_store_has_to_convert_next_first(int numalgo)
    {
        foreach (var converts in new[] { true, false })
        {
            var store = new TableMediationStore();
            await using var mediator = await MediatorTestServer.StartAsync(o =>
            {
                o.Mediator = m => m.CoordinateMediation.UseAsForwardRecipientRegistry = false;
                o.ConfigureServices = s => s.AddSingleton<IMediationStore>(store).AddSingleton<IForwardRecipientRegistry>(new StoreRegistry(store, converts));
            });
            var bob = await mediator.NewPeerAsync();
            var contact = await TwoSpellings.MintAsync(numalgo);
            await mediator.EnrolAsync(bob, contact.Long);

            await ForwardNoteAsync(mediator, await mediator.NewSenderAsync(), contact, contact.Long);

            mediator.Outcomes.Should().Equal(converts ? ForwardOutcomes.Queued : ForwardOutcomes.DroppedUnknown);
        }
    }

    // ---- helpers ----------------------------------------------------------------------------------

    /// <summary>Alice's message, encrypted to the long spelling (the one her default resolver knows), in a forward whose <c>next</c> is <paramref name="next"/>.</summary>
    private static async Task<Message> ForwardNoteAsync(MediatorTestServer mediator, MediatorSender alice, TwoSpellings to, string next)
    {
        var note = alice.Note(to.Long);
        var (packed, _) = await alice.ForwardAsync(mediator.Did, next, await alice.AuthcryptAsync(note, to.Long));
        (await mediator.PostAsync(packed)).Status.Should().Be(HttpStatusCode.Accepted);
        await mediator.FlushAsync();
        return note;
    }

    private static async Task<RecipientUpdateOutcome> UpdateAsync(MediatorTestServer mediator, TestPeer peer, string recipient, RecipientUpdateAction action)
    {
        var answer = await mediator.AskAsync(peer, CoordinateMediation.CreateRecipientUpdate(peer.Did, mediator.Did, new[] { new RecipientUpdate(recipient, action) }));
        CoordinateMediation.TryParseRecipientUpdateResponse(answer.Message, out var results).Should().BeTrue();
        var result = results!.Should().ContainSingle().Subject;
        result.RecipientDid.Should().Be(recipient, "a result repeats the DID as it was sent");
        return result.Result;
    }

    private sealed class RecordingPolicy : IMediationPolicy
    {
        public ConcurrentQueue<(string Peer, string Recipient)> Registrations { get; } = new();

        public ValueTask<MediationDecision> OnMediateRequestAsync(string peerDid, ProtocolContext context, CancellationToken ct) => new(MediationDecision.Grant);

        public ValueTask<bool> MayRegisterAsync(string peerDid, string recipientDid, ProtocolContext context, CancellationToken ct)
        {
            Registrations.Enqueue((peerDid, recipientDid));
            return new ValueTask<bool>(true);
        }
    }

    private sealed class RecordingRoutingKeys : IRecipientRoutingKeyProvider
    {
        public ConcurrentQueue<string> Asked { get; } = new();

        public ValueTask<IReadOnlyList<Jwk>> GetAsync(string recipientDid, CancellationToken ct)
        {
            Asked.Enqueue(recipientDid);
            return new ValueTask<IReadOnlyList<Jwk>>(Array.Empty<Jwk>());
        }
    }

    private sealed class RecordingDirectory : IRecipientEndpointDirectory
    {
        public ConcurrentQueue<string> Asked { get; } = new();

        public ValueTask<Uri?> FindAsync(string grantPeerDid, CancellationToken ct)
        {
            Asked.Enqueue(grantPeerDid);
            return new ValueTask<Uri?>((Uri?)null);
        }
    }

    /// <summary>A host's own registry over the mediation store, which converts <c>next</c> or forgets to.</summary>
    private sealed class StoreRegistry(IMediationStore store, bool converts) : IForwardRecipientRegistry
    {
        public async ValueTask<bool> IsRegisteredAsync(string recipientDid, CancellationToken ct)
            => (converts ? RecipientDids.Canonicalize(recipientDid) : recipientDid) is { } did && await store.FindGrantByRecipientDidAsync(did, ct) is not null;
    }

    /// <summary>A host's own registry, holding one DID by its canonical form.</summary>
    private sealed class RecordingRegistry(string registered) : IForwardRecipientRegistry
    {
        public ConcurrentQueue<string> Asked { get; } = new();

        public ValueTask<bool> IsRegisteredAsync(string recipientDid, CancellationToken ct)
        {
            Asked.Enqueue(recipientDid);
            return new ValueTask<bool>(RecipientDids.Canonicalize(recipientDid) == registered);
        }
    }
}
