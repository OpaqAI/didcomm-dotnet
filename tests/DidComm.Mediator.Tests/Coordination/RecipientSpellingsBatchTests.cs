using AwesomeAssertions;
using DidComm.Mediator.Coordination;
using DidComm.TestSupport;
using Xunit;
using static DidComm.Mediator.Tests.Coordination.HandlerMessages;

namespace DidComm.Mediator.Tests.Coordination;

/// <summary>
/// Batches that mix the two spellings of did:peer DIDs (#126, FR-MED-05, FR-MED-06, FR-MED-08): the
/// outcomes, the listing and its paging, the limits and the counters, and two grants that race.
/// </summary>
public sealed class RecipientSpellingsBatchTests
{
    private const RecipientUpdateOutcome Success = RecipientUpdateOutcome.Success;
    private const RecipientUpdateOutcome NoChange = RecipientUpdateOutcome.NoChange;
    private const RecipientUpdateOutcome ClientError = RecipientUpdateOutcome.ClientError;
    private const RecipientUpdateOutcome ServerError = RecipientUpdateOutcome.ServerError;

    /// <summary>
    /// Two grants, small limits, and random batches of adds and removes in random spellings through
    /// Coordinate Mediation 3.0 and 2.0, against a model that knows which spellings belong together.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task Random_mixed_batches_through_both_versions_match_a_model_that_knows_the_pairs(int seed)
    {
        const int perGrant = 5, perStore = 8;
        var random = new Random(seed);
        await using var fixture = HandlerFixture.Create(o => (o.MaxRecipientsPerGrant, o.MaxRecipients) = (perGrant, perStore));
        var mediator = (await fixture.NewPeerAsync()).Did;
        var peers = new[] { (await fixture.NewPeerAsync()).Did, (await fixture.NewPeerAsync()).Did };
        foreach (var peer in peers)
            await fixture.EnrolAsync(peer, mediator);

        // Each recipient: the spellings it can be written in. Other methods have one.
        var recipients = new List<string[]> { new[] { "did:key:z6MkOther" }, new[] { "did:web:example.com%3A8443:bob" } };
        for (var i = 0; i < 10; i++)
        {
            var did = await TwoSpellings.MintAsync(i % 2 == 0 ? 2 : 4);
            recipients.Add(new[] { did.Long, did.Short });
        }

        // The model: per grant, in registration order, which recipient and how it was spelled.
        var model = peers.ToDictionary(p => p, _ => new List<(int Recipient, string Listed)>());
        for (var round = 0; round < 60; round++)
        {
            var peer = peers[random.Next(2)];
            var expected = new List<RecipientUpdateResult>();
            var batch = new List<RecipientUpdate>();
            for (var n = random.Next(1, 12); n > 0; n--)
            {
                var which = random.Next(recipients.Count);
                var spelling = recipients[which][random.Next(recipients[which].Length)];
                var mine = model[peer];
                if (random.Next(5) < 3)
                {
                    var outcome = mine.Exists(r => r.Recipient == which) ? NoChange
                        : model.Values.Any(l => l.Exists(r => r.Recipient == which)) ? ClientError
                        : mine.Count >= perGrant ? ClientError
                        : model.Values.Sum(l => l.Count) >= perStore ? ServerError
                        : Success;
                    if (outcome == Success)
                        mine.Add((which, spelling));
                    batch.Add(Add(spelling));
                    expected.Add(Added(spelling, outcome));
                }
                else
                {
                    batch.Add(Remove(spelling));
                    expected.Add(Removed(spelling, mine.RemoveAll(r => r.Recipient == which) == 1 ? Success : ClientError));
                }
            }

            var actual = random.Next(2) == 0
                ? await fixture.UpdateAsync(peer, mediator, batch.ToArray())
                : await fixture.Update20Async(peer, mediator, batch.ToArray());

            actual.Should().Equal(expected, "round {0}", round);
            fixture.Memory.RecipientCount.Should().Be(model.Values.Sum(l => l.Count));
            foreach (var p in peers)
                (await PagedAsync(fixture, p, mediator, random.Next(1, 4), v2: random.Next(2) == 0)).Should().Equal(model[p].Select(r => r.Listed));
            for (var i = 0; i < recipients.Count; i++)
            {
                var owner = peers.SingleOrDefault(p => model[p].Exists(r => r.Recipient == i));
                foreach (var spelling in recipients[i])
                {
                    var grant = await fixture.Memory.FindGrantByRecipientDidAsync(spelling, default);
                    (grant?.PeerDid).Should().Be(owner, "round {0}, recipient {1}", round, i);
                }
            }
        }

        // Every spelling is free again afterwards, and the room the limits count is given back.
        foreach (var peer in peers)
            (await fixture.Memory.RevokeAsync(peer, default)).Should().BeTrue();
        fixture.Memory.RecipientCount.Should().Be(0);
        fixture.Memory.GrantCount.Should().Be(0);
        foreach (var spelling in recipients.SelectMany(r => r))
            (await fixture.Memory.FindGrantByRecipientDidAsync(spelling, default)).Should().BeNull();
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task At_either_limit_the_other_spelling_of_a_held_did_is_still_no_change_and_takes_no_room(int numalgo)
    {
        await using var fixture = HandlerFixture.Create(o => (o.MaxRecipientsPerGrant, o.MaxRecipients) = (2, 3));
        var mediator = (await fixture.NewPeerAsync()).Did;
        var bob = (await fixture.NewPeerAsync()).Did;
        var mallory = (await fixture.NewPeerAsync()).Did;
        await fixture.EnrolAsync(bob, mediator);
        await fixture.EnrolAsync(mallory, mediator);
        var (first, second, third, fourth) = (await TwoSpellings.MintAsync(numalgo), await TwoSpellings.MintAsync(numalgo), await TwoSpellings.MintAsync(numalgo), await TwoSpellings.MintAsync(numalgo));

        // Bob's grant is full after two DIDs, however they are spelled.
        (await fixture.UpdateAsync(bob, mediator, Add(first.Long), Add(first.Short), Add(second.Short), Add(second.Long), Add(third.Long), Add(first.Short)))
            .Should().Equal(Added(first.Long, Success), Added(first.Short, NoChange), Added(second.Short, Success), Added(second.Long, NoChange), Added(third.Long, ClientError), Added(first.Short, NoChange));
        // The store is full after the third. Another grant's DID is a client_error before the limit is looked at.
        (await fixture.UpdateAsync(mallory, mediator, Add(third.Short), Add(third.Long), Add(fourth.Long), Add(first.Short)))
            .Should().Equal(Added(third.Short, Success), Added(third.Long, NoChange), Added(fourth.Long, ServerError), Added(first.Short, ClientError));
        fixture.Memory.RecipientCount.Should().Be(3);

        // A remove by the other spelling makes room for exactly one.
        (await fixture.UpdateAsync(bob, mediator, Remove(first.Short), Remove(first.Long), Add(fourth.Short), Add(first.Long)))
            .Should().Equal(Removed(first.Short, Success), Removed(first.Long, ClientError), Added(fourth.Short, Success), Added(first.Long, ClientError));
        (await fixture.RegisteredAsync(bob)).Should().Equal(second.Short, fourth.Short);
        fixture.Memory.RecipientCount.Should().Be(3);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task When_two_grants_add_the_two_spellings_of_one_did_at_once_exactly_one_gets_it(int numalgo)
    {
        const string bob = "did:example:bob", mallory = "did:example:mallory";
        var store = new InMemoryMediationStore();
        foreach (var peer in new[] { bob, mallory })
            await store.GrantAsync(new MediationGrant(peer, new[] { "did:example:mediator" }), default);
        var did = await TwoSpellings.MintAsync(numalgo);
        var wins = new Dictionary<string, int> { [bob] = 0, [mallory] = 0 };

        for (var round = 0; round < 3000; round++)
        {
            using var start = new Barrier(2);
            var (bobs, mallorys) = round % 2 == 0 ? (did.Long, did.Short) : (did.Short, did.Long);
            var racers = new[] { (bob, bobs), (mallory, mallorys) }.Select(r => Task.Run(async () =>
            {
                start.SignalAndWait();
                return (await store.UpdateRecipientsAsync(r.Item1, new[] { new RecipientChange(r.Item2, RecipientUpdateAction.Add) }, default))[0];
            })).ToArray();
            var outcomes = await Task.WhenAll(racers);

            outcomes.Should().BeEquivalentTo(new[] { RecipientStoreOutcome.Added, RecipientStoreOutcome.OwnedByAnotherGrant });
            var (winner, listed) = outcomes[0] == RecipientStoreOutcome.Added ? (bob, bobs) : (mallory, mallorys);
            wins[winner]++;
            store.RecipientCount.Should().Be(1);
            foreach (var spelling in new[] { did.Long, did.Short })
                (await store.FindGrantByRecipientDidAsync(spelling, default))!.PeerDid.Should().Be(winner);
            (await store.ListRecipientsAsync(winner, 0, 10, default)).Dids.Should().Equal(listed);

            var other = round % 4 < 2 ? did.Long : did.Short;
            (await store.UpdateRecipientsAsync(winner, new[] { new RecipientChange(other, RecipientUpdateAction.Remove) }, default))[0].Should().Be(RecipientStoreOutcome.Removed);
            store.RecipientCount.Should().Be(0);
        }

        wins.Values.Sum().Should().Be(3000);
    }

    private static async Task<List<string>> PagedAsync(HandlerFixture fixture, string peer, string mediator, int size, bool v2)
    {
        var all = new List<string>();
        while (true)
        {
            var paging = new RecipientQueryPaging(size, all.Count);
            var (page, pagination) = v2 ? await fixture.Query20Async(peer, mediator, paging) : await fixture.QueryAsync(peer, mediator, paging);
            all.AddRange(page);
            pagination!.Count.Should().Be(page.Count);
            pagination.Offset.Should().Be(all.Count - page.Count);
            if (pagination.Remaining == 0)
                return all;
            page.Should().HaveCount(size, "a page that is not the last one is full");
        }
    }
}
