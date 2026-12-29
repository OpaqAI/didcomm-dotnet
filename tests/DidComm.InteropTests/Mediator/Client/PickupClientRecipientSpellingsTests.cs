using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using DidComm.Facade;
using DidComm.InteropTests.AspNetCore;
using DidComm.Mediator.Client;
using DidComm.Messages;
using DidComm.Protocols.Routing;
using DidComm.TestSupport;
using Xunit;

namespace DidComm.InteropTests.Mediator.Client;

/// <summary>
/// #126, the wallet's side: <see cref="PickupClient.FetchAsync"/> under a recipient DID filter takes a
/// message for that DID's when the key that opened it is under either spelling of the DID, and a
/// message that comes encrypted to each spelling reaches the application once.
/// </summary>
public sealed class PickupClientRecipientSpellingsTests
{
    /// <summary>did:peer method, then whether the message was encrypted to, and is fetched by, the long spelling.</summary>
    [Theory]
    [InlineData(2, true, true)]
    [InlineData(2, true, false)]
    [InlineData(2, false, true)]
    [InlineData(2, false, false)]
    [InlineData(4, true, true)]
    [InlineData(4, true, false)]
    [InlineData(4, false, true)]
    [InlineData(4, false, false)]
    public async Task A_message_is_opened_whichever_spelling_it_was_encrypted_to_and_fetched_by(int numalgo, bool encryptedToLong, bool filterLong)
    {
        // The default resolver can't resolve a short spelling, so a wallet on it opens only what was
        // encrypted to the long one; for the rest its host has a resolver that knows both.
        await using var w = await Wallet.CreateAsync(numalgo, resolvesBoth: !encryptedToLong);
        var id = await w.SendAsync(encryptedToLong ? w.Contact.Long : w.Contact.Short);

        var batch = await w.Harness.Pickup.FetchAsync(w.Mediator.Did, w.Account.Did, 10, filterLong ? w.Contact.Long : w.Contact.Short);

        var item = batch.Items.Should().ContainSingle().Subject;
        item.Error.Should().BeNull();
        item.Unpacked!.Message.Id.Should().Be(id);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task A_message_another_dids_key_opened_is_still_a_failed_item_under_either_spelling(int numalgo)
    {
        await using var w = await Wallet.CreateAsync(numalgo, resolvesBoth: false);
        var other = await TwoSpellings.MintAsync(numalgo);
        w.Harness.Hold(w.Mediator.Own(other.Peer(useLong: true)));
        await w.SendAsync(other.Long); // queued for the contact's DID, encrypted to another DID of the wallet

        foreach (var filter in new[] { w.Contact.Long, w.Contact.Short })
        {
            var batch = await w.Harness.Pickup.FetchAsync(w.Mediator.Did, w.Account.Did, 10, filter);

            var item = batch.Items.Should().ContainSingle().Subject;
            item.Unpacked.Should().BeNull();
            item.Error.Should().BeOfType<MediationProtocolException>().Which.Message.Should().Contain("another of your DIDs");
            w.Mediator.Clock.Advance(TimeSpan.FromSeconds(61)); // past the lease
        }
    }

    /// <summary>did:peer method, the filter, whether the copy for the long spelling comes first, and whether each copy is fetched on its own.</summary>
    public static TheoryData<int, string, bool, bool> Copies()
    {
        var cases = new TheoryData<int, string, bool, bool>();
        foreach (var numalgo in new[] { 2, 4 })
        foreach (var filter in new[] { "long", "short", "none" })
        foreach (var longFirst in new[] { true, false })
        foreach (var twoFetches in new[] { false, true })
            cases.Add(numalgo, filter, longFirst, twoFetches);
        return cases;
    }

    /// <summary>
    /// A sender that knows both spellings may encrypt one message to each. The mediator keeps both
    /// copies in one mailbox and both open, so the wallet returns the first and acknowledges the second
    /// as a repeat (FR-PICK-11).
    /// </summary>
    [Theory]
    [MemberData(nameof(Copies))]
    public async Task One_message_encrypted_to_each_spelling_is_returned_once(int numalgo, string filter, bool longFirst, bool twoFetches)
    {
        await using var w = await Wallet.CreateAsync(numalgo, resolvesBoth: true);
        var note = w.Note();
        var (first, second) = longFirst ? (w.Contact.Long, w.Contact.Short) : (w.Contact.Short, w.Contact.Long);
        var did = filter switch { "long" => w.Contact.Long, "short" => w.Contact.Short, _ => null };
        var items = new List<PickupItem>();

        await w.SendAsync(note, first);
        if (twoFetches)
            items.AddRange((await w.Harness.Pickup.FetchAsync(w.Mediator.Did, w.Account.Did, 10, did)).Items);
        await w.SendAsync(note, second);
        Qa2.MessageCount(w.Mediator).Should().Be(twoFetches ? 1 : 2, "precondition: every copy is a message of its own to the mediator");
        items.AddRange((await w.Harness.Pickup.FetchAsync(w.Mediator.Did, w.Account.Did, 10, did)).Items);

        var item = items.Should().ContainSingle("the second copy is a repeat of the first").Subject;
        item.Error.Should().BeNull();
        item.Unpacked!.Message.Id.Should().Be(note.Id);
        item.Unpacked.RecipientKid.Should().StartWith(first + "#", "the copy that came first is the one returned");
        Qa2.MessageCount(w.Mediator).Should().Be(0, "both copies were acknowledged");
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(2, false)]
    [InlineData(4, true)]
    [InlineData(4, false)]
    public async Task One_message_encrypted_to_each_spelling_is_yielded_once_by_a_live_stream(int numalgo, bool longFirst)
    {
        var observer = new PickupRequestObserver();
        await using var w = await Wallet.CreateAsync(numalgo, resolvesBoth: true, observer);
        var note = w.Note(w.Contact.Long, w.Contact.Short); // this one also names both in its 'to'
        var (first, second) = longFirst ? (w.Contact.Long, w.Contact.Short) : (w.Contact.Short, w.Contact.Long);

        using var cts = new CancellationTokenSource();
        var stream = w.Harness.Pickup.ReceiveLiveAsync(w.Mediator.Did, w.Account.Did, w.Harness.WebSocketEndpoint, cts.Token).GetAsyncEnumerator();
        var pending = stream.MoveNextAsync().AsTask();
        await observer.WaitForAsync(w.Account.Did, 2);
        await w.SendAsync(note, first);
        await w.SendAsync(note, second);
        await w.Mediator.PushesIdleAsync();

        (await PickupE2E.Within(pending)).Should().BeTrue();
        stream.Current.Error.Should().BeNull();
        stream.Current.Unpacked!.Message.Id.Should().Be(note.Id);
        var next = stream.MoveNextAsync().AsTask();
        await Qa2.StoreHoldsAsync(w.Mediator, 0, "the second copy was acknowledged with the first");
        next.IsCompleted.Should().BeFalse("the second copy is not yielded");
        await PickupE2E.StopAsync(stream, next, cts);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task The_same_message_to_two_dids_of_the_wallet_is_two_items(int numalgo)
    {
        await using var w = await Wallet.CreateAsync(numalgo, resolvesBoth: true);
        var other = await TwoSpellings.MintAsync(numalgo);
        w.Harness.Hold(w.Mediator.Own(other.Peer(useLong: true)));
        await w.Mediator.AddRecipientsAsync(w.Account, new[] { other.Long });
        var note = w.Note();

        await w.SendAsync(note, w.Contact.Long);
        await w.SendAsync(note, other.Long, next: other.Long);
        var batch = await w.Harness.Pickup.FetchAsync(w.Mediator.Did, w.Account.Did, 10);

        batch.Items.Should().HaveCount(2).And.OnlyContain(i => i.Error == null && i.Unpacked!.Message.Id == note.Id);
        batch.Items.Select(i => i.Unpacked!.RecipientKid!.Split('#')[0]).Should().Equal(w.Contact.Long, other.Long);
        Qa2.MessageCount(w.Mediator).Should().Be(0);
    }

    /// <summary>A wallet enrolled under an account DID, with one contact DID registered by its long spelling and keys under both.</summary>
    private sealed class Wallet : IAsyncDisposable
    {
        private readonly TestPeer _alice;

        private Wallet(MediatorTestServer mediator, MediatorClientHarness harness, TestPeer account, TwoSpellings contact, TestPeer alice)
        {
            Mediator = mediator;
            Harness = harness;
            Account = account;
            Contact = contact;
            _alice = alice;
        }

        public MediatorTestServer Mediator { get; }
        public MediatorClientHarness Harness { get; }
        public TestPeer Account { get; }
        public TwoSpellings Contact { get; }

        /// <param name="live">Given: the wallet also connects over a WebSocket, and this sees its requests.</param>
        public static async Task<Wallet> CreateAsync(int numalgo, bool resolvesBoth, PickupRequestObserver? live = null)
        {
            var contact = await TwoSpellings.MintAsync(numalgo);
            var mediator = live is null ? await MediatorTestServer.StartAsync() : await PickupE2E.StartMediatorAsync(live);
            var harness = await MediatorClientHarness.CreateAsync(mediator, o =>
            {
                o.UseWebSocket = live is not null;
                if (resolvesBoth)
                    o.DidComm = b => BothSpellingsResolver.Install(contact.Long)(b.Services);
            });
            var account = await harness.NewPeerAsync();
            harness.Hold(mediator.Own(contact.Peer(useLong: true)));
            harness.Hold(mediator.Own(contact.Peer(useLong: false)));
            await mediator.EnrolAsync(account, contact.Long);
            // A sender whose own resolver knows both spellings of the contact.
            var alice = mediator.Own(TestPeer.Create(await MediatorCast.MintAsync(), BothSpellingsResolver.Install(contact.Long)));
            return new Wallet(mediator, harness, account, contact, alice);
        }

        /// <summary>A note from Alice; its <c>to</c> names <paramref name="to"/>, or is left out.</summary>
        public Message Note(params string[] to)
        {
            var note = new MessageBuilder()
                .WithType("https://didcomm.org/basicmessage/2.0/message")
                .WithFrom(_alice.Did)
                .WithBody(new JsonObject { ["content"] = "hello" });
            return (to.Length == 0 ? note : note.WithTo(to)).Build();
        }

        /// <summary>A new note, encrypted to <paramref name="to"/>, in a forward for the contact DID. Returns its id.</summary>
        public async Task<string> SendAsync(string to)
        {
            var note = Note(to);
            await SendAsync(note, to);
            return note.Id;
        }

        /// <summary>Encrypt <paramref name="note"/> to <paramref name="to"/> and send it in a forward for <paramref name="next"/>, by default the contact DID.</summary>
        public async Task SendAsync(Message note, string to, string? next = null)
        {
            var inner = (await _alice.Client.PackEncryptedAsync(note, new PackEncryptedOptions(Recipients: new[] { to }, From: _alice.Did, Forward: false))).Message;
            var forward = ForwardMessage.Create(Mediator.Did, next ?? Contact.Long, new[] { inner });
            var packed = (await _alice.Client.PackEncryptedAsync(forward, new PackEncryptedOptions(Recipients: new[] { Mediator.Did }, From: null, Forward: false))).Message;
            (await Mediator.PostAsync(packed)).Status.Should().Be(HttpStatusCode.Accepted);
            await Mediator.FlushAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await Harness.DisposeAsync();
            await Mediator.DisposeAsync();
        }
    }
}
