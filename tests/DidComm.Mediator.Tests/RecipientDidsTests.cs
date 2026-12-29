using AwesomeAssertions;
using DidComm.Mediator.Coordination;
using DidComm.Mediator.Pickup;
using DidComm.TestSupport;
using Xunit;

namespace DidComm.Mediator.Tests;

/// <summary>
/// What host code gets for the two spellings of a did:peer DID (#126): <see cref="RecipientDids"/>,
/// <see cref="RecipientChange"/>, and the in-memory stores called directly.
/// </summary>
public sealed class RecipientDidsTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    private static readonly CancellationToken None = CancellationToken.None;
    private const string Peer = "did:example:peer";

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task Canonicalize_gives_both_spellings_one_form_and_a_change_carries_it_with_the_did_as_sent(int numalgo)
    {
        var did = await TwoSpellings.MintAsync(numalgo);

        foreach (var spelling in new[] { did.Long, did.Short })
        {
            RecipientDids.Canonicalize(spelling).Should().Be(did.Short);
            RecipientDids.Canonicalize(spelling + "#key-1").Should().Be(did.Short, "a DID URL counts as its DID");

            var change = new RecipientChange(spelling, RecipientUpdateAction.Remove);
            change.RecipientDid.Should().Be(did.Short);
            change.SentAs.Should().Be(spelling);
            change.Action.Should().Be(RecipientUpdateAction.Remove);
        }
    }

    [Fact]
    public async Task A_value_no_recipient_can_have_is_null_to_Canonicalize_and_refused_by_a_change()
    {
        var bob = await TwoSpellings.MintAsync(4);
        var forged = await ForgeAsync(bob);

        RecipientDids.Canonicalize(forged).Should().BeNull();
        RecipientDids.Canonicalize("not a DID").Should().BeNull();
        RecipientDids.Canonicalize("did:example:" + new string('a', 4096)).Should().BeNull();

        foreach (var value in new[] { forged, bob.Long + "#key-1", "not a DID", "", "did:example:" + new string('a', 2048 - "did:example:".Length + 1) })
        {
            var act = () => new RecipientChange(value, RecipientUpdateAction.Add);
            var refusal = act.Should().Throw<ArgumentException>().WithParameterName("did").Which;
            if (value.Length > 0)
                refusal.Message.Should().NotContain(value);
        }
        var missing = () => new RecipientChange(null!, RecipientUpdateAction.Add);
        missing.Should().Throw<ArgumentNullException>().WithParameterName("did");
    }

    /// <summary>A store applies whatever is not a removal as an add, so a change with another action must not exist.</summary>
    [Theory]
    [InlineData(99)]
    [InlineData(2)]
    [InlineData(-1)]
    public async Task A_change_with_an_action_the_protocol_does_not_define_is_refused_and_registers_nothing(int action)
    {
        var bob = await TwoSpellings.MintAsync(2);
        var store = new InMemoryMediationStore(new CoordinateMediationOptions());
        await store.GrantAsync(new MediationGrant(Peer, new[] { "did:example:routing" }), None);

        var act = async () => await store.UpdateRecipientsAsync(Peer, new[] { new RecipientChange(bob.Long, (RecipientUpdateAction)action) }, None);

        (await act.Should().ThrowExactlyAsync<ArgumentOutOfRangeException>()).Which.ParamName.Should().Be("action");
        (await store.ListRecipientsAsync(Peer, 0, 10, None)).Total.Should().Be(0);
        (await store.FindGrantByRecipientDidAsync(bob.Long, None)).Should().BeNull();
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task The_in_memory_mediation_store_takes_either_spelling(int numalgo)
    {
        var did = await TwoSpellings.MintAsync(numalgo);
        foreach (var (first, second) in new[] { (did.Long, did.Short), (did.Short, did.Long) })
        {
            var store = new InMemoryMediationStore(new CoordinateMediationOptions());
            await store.GrantAsync(new MediationGrant(Peer, new[] { "did:example:mediator" }), None);

            (await store.UpdateRecipientsAsync(Peer, new[] { Change(first, RecipientUpdateAction.Add), Change(second, RecipientUpdateAction.Add) }, None))
                .Should().Equal(RecipientStoreOutcome.Added, RecipientStoreOutcome.AlreadyRegistered);
            (await store.FindGrantByRecipientDidAsync(first, None))!.PeerDid.Should().Be(Peer);
            (await store.FindGrantByRecipientDidAsync(second, None))!.PeerDid.Should().Be(Peer);
            (await store.ListRecipientsAsync(Peer, 0, 10, None)).Dids.Should().Equal(first);
            (await store.UpdateRecipientsAsync(Peer, new[] { Change(second, RecipientUpdateAction.Remove) }, None))
                .Should().Equal(RecipientStoreOutcome.Removed);
            (await store.FindGrantByRecipientDidAsync(first, None)).Should().BeNull();
        }

        static RecipientChange Change(string spelling, RecipientUpdateAction action) => new(spelling, action);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task The_in_memory_message_store_takes_either_spelling(int numalgo)
    {
        var did = await TwoSpellings.MintAsync(numalgo);
        foreach (var (stored, asked) in new[] { (did.Long, did.Short), (did.Short, did.Long), (did.Long, did.Long) })
        {
            var store = new InMemoryMessageStore();
            await store.EnqueueAsync(Record("one", stored), null, Now, None);
            await store.EnqueueAsync(Record("other", "did:example:other"), null, Now, None);

            (await store.GetStatusAsync(Peer, asked, Now, None)).MessageCount.Should().Be(1);
            var leased = await store.LeaseAsync(new MessageLeaseRequest(Peer, asked, 10, long.MaxValue, Now, new MessageLease(null, Now.AddMinutes(1))), None);
            leased.Should().ContainSingle().Which.RecipientDid.Should().Be(did.Short, "a record names the canonical form, however it was written");
            (await store.PurgeRecipientAsync(Peer, asked, None)).Should().Be(1);
            store.MessageCount.Should().Be(1);
        }
    }

    [Fact]
    public async Task The_in_memory_stores_refuse_a_long_form_with_the_wrong_hash_and_change_nothing()
    {
        var bob = await TwoSpellings.MintAsync(4);
        var forged = await ForgeAsync(bob);
        var mediation = new InMemoryMediationStore(new CoordinateMediationOptions());
        await mediation.GrantAsync(new MediationGrant(Peer, new[] { "did:example:mediator" }), None);
        await mediation.UpdateRecipientsAsync(Peer, new[] { new RecipientChange(bob.Long, RecipientUpdateAction.Add) }, None);
        var messages = new InMemoryMessageStore();
        await messages.EnqueueAsync(Record("one", bob.Long), null, Now, None);

        foreach (var (call, parameter) in new (Func<Task>, string)[]
        {
            (async () => await mediation.FindGrantByRecipientDidAsync(forged, None), "recipientDid"),
            (async () => await messages.EnqueueAsync(Record("two", forged), null, Now, None), "message"),
            (async () => await messages.LeaseAsync(new MessageLeaseRequest(Peer, forged, 10, long.MaxValue, Now, new MessageLease(null, Now.AddMinutes(1))), None), "request"),
            (async () => await messages.GetStatusAsync(Peer, forged, Now, None), "recipientDid"),
            (async () => await messages.PurgeRecipientAsync(Peer, forged, None), "recipientDid"),
        })
        {
            var refusal = (await call.Should().ThrowAsync<ArgumentException>()).Which;
            refusal.ParamName.Should().Be(parameter);
            refusal.Message.Should().NotContain(bob.Short);
        }

        messages.MessageCount.Should().Be(1);
        (await messages.GetStatusAsync(Peer, null, Now, None)).MessageCount.Should().Be(1, "and nothing was leased");
        (await messages.LeaseAsync(new MessageLeaseRequest(Peer, null, 10, long.MaxValue, Now, new MessageLease(null, Now.AddMinutes(1))), None)).Should().ContainSingle();
    }

    private static QueuedMessage Record(string id, string recipientDid) => new(id, Peer, recipientDid, StandInJwe.OfSize(100, 1), Now);

    // Bob's hash with another document behind it.
    private static async Task<string> ForgeAsync(TwoSpellings bob)
    {
        var mallory = await TwoSpellings.MintAsync(4);
        return bob.Short + mallory.Long[mallory.Short.Length..];
    }
}
