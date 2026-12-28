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
/// message for that DID's when the key that opened it is under either spelling of the DID.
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

        public static async Task<Wallet> CreateAsync(int numalgo, bool resolvesBoth)
        {
            var contact = await TwoSpellings.MintAsync(numalgo);
            var mediator = await MediatorTestServer.StartAsync();
            var harness = await MediatorClientHarness.CreateAsync(mediator, o =>
            {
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

        /// <summary>A note from Alice, encrypted to <paramref name="to"/>, in a forward for the contact DID. Returns its id.</summary>
        public async Task<string> SendAsync(string to)
        {
            var note = new MessageBuilder()
                .WithType("https://didcomm.org/basicmessage/2.0/message")
                .WithFrom(_alice.Did)
                .WithTo(to)
                .WithBody(new JsonObject { ["content"] = "hello" })
                .Build();
            var inner = (await _alice.Client.PackEncryptedAsync(note, new PackEncryptedOptions(Recipients: new[] { to }, From: _alice.Did, Forward: false))).Message;
            var forward = ForwardMessage.Create(Mediator.Did, Contact.Long, new[] { inner });
            var packed = (await _alice.Client.PackEncryptedAsync(forward, new PackEncryptedOptions(Recipients: new[] { Mediator.Did }, From: null, Forward: false))).Message;
            (await Mediator.PostAsync(packed)).Status.Should().Be(HttpStatusCode.Accepted);
            await Mediator.FlushAsync();
            return note.Id;
        }

        public async ValueTask DisposeAsync()
        {
            await Harness.DisposeAsync();
            await Mediator.DisposeAsync();
        }
    }
}
