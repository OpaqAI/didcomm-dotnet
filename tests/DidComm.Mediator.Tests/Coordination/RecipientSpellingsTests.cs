using AwesomeAssertions;
using DidComm.Mediator.Coordination;
using DidComm.TestSupport;
using Xunit;
using static DidComm.Mediator.Tests.Coordination.HandlerMessages;

namespace DidComm.Mediator.Tests.Coordination;

/// <summary>
/// The two spellings of a did:peer DID are one recipient to a registration (#126, FR-MED-05): a
/// did:peer:2 and its did:peer:3, and the long and the short form of a did:peer:4. Through the real
/// handlers of Coordinate Mediation 3.0 and 2.0.
/// </summary>
public sealed class RecipientSpellingsTests
{
    private const RecipientUpdateOutcome Success = RecipientUpdateOutcome.Success;
    private const RecipientUpdateOutcome NoChange = RecipientUpdateOutcome.NoChange;
    private const RecipientUpdateOutcome ClientError = RecipientUpdateOutcome.ClientError;

    /// <summary>did:peer method, Coordinate Mediation 2.0 or 3.0, and which spelling comes first.</summary>
    public static TheoryData<int, bool, bool> Cases
    {
        get
        {
            var data = new TheoryData<int, bool, bool>();
            foreach (var numalgo in new[] { 2, 4 })
            {
                foreach (var v2 in new[] { false, true })
                {
                    data.Add(numalgo, v2, true);
                    data.Add(numalgo, v2, false);
                }
            }
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Another_peer_cannot_register_the_other_spelling_of_a_registered_did(int numalgo, bool v2, bool longFirst)
    {
        await using var w = await World.CreateAsync(v2);
        var contact = await TwoSpellings.MintAsync(numalgo);
        var (bobs, other) = longFirst ? (contact.Long, contact.Short) : (contact.Short, contact.Long);

        (await w.UpdateAsync(w.Bob, Add(bobs))).Should().Equal(Added(bobs, Success));
        (await w.UpdateAsync(w.Mallory, Add(other), Add(bobs), Remove(other)))
            .Should().Equal(Added(other, ClientError), Added(bobs, ClientError), Removed(other, ClientError));

        (await w.ListAsync(w.Mallory)).Should().BeEmpty();
        (await w.ListAsync(w.Bob)).Should().Equal(bobs);
        foreach (var spelling in new[] { bobs, other })
            (await w.Fixture.Memory.FindGrantByRecipientDidAsync(spelling, default))!.PeerDid.Should().Be(w.Bob);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task One_grant_holds_a_did_once_lists_it_as_registered_and_removes_it_by_either_spelling(int numalgo, bool v2, bool longFirst)
    {
        await using var w = await World.CreateAsync(v2);
        var contact = await TwoSpellings.MintAsync(numalgo);
        var (first, second) = longFirst ? (contact.Long, contact.Short) : (contact.Short, contact.Long);

        // Every result repeats the DID as this request spelled it.
        (await w.UpdateAsync(w.Bob, Add(first), Add(second))).Should().Equal(Added(first, Success), Added(second, NoChange));
        (await w.UpdateAsync(w.Bob, Add(second))).Should().Equal(Added(second, NoChange));
        (await w.ListAsync(w.Bob)).Should().Equal(new[] { first }, "a listing shows the DID as it was registered");
        w.Fixture.Memory.RecipientCount.Should().Be(1);

        (await w.UpdateAsync(w.Bob, Remove(second), Remove(first))).Should().Equal(Removed(second, Success), Removed(first, ClientError));
        (await w.ListAsync(w.Bob)).Should().BeEmpty();

        // And the DID is free again, in either spelling.
        (await w.UpdateAsync(w.Mallory, Add(second))).Should().Equal(Added(second, Success));
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(2, true)]
    [InlineData(4, false)]
    [InlineData(4, true)]
    public async Task The_mediator_refuses_both_spellings_of_its_own_dids(int numalgo, bool v2)
    {
        // The DID a request was sent to, and a second one the host lists among its routing DIDs, here
        // in its short spelling.
        var own = await TwoSpellings.MintAsync(numalgo);
        var routing = await TwoSpellings.MintAsync(numalgo);
        await using var w = await World.CreateAsync(v2, own, o => o.RoutingDids.Add(routing.Short));
        var grant = await w.Fixture.Memory.GetGrantAsync(w.Mallory, default);
        grant!.RoutingDids.Should().Equal(new[] { routing.Short }, "so only the request itself names the mediator's DID");

        (await w.UpdateAsync(w.Mallory, Add(own.Long), Add(own.Short), Add(routing.Long), Add(routing.Short)))
            .Should().OnlyContain(r => r.Result == ClientError);

        w.Fixture.Memory.RecipientCount.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_did_peer_4_long_form_with_the_wrong_hash_is_a_client_error_that_no_store_or_policy_sees(bool v2)
    {
        await using var w = await World.CreateAsync(v2, fakes: true);
        var bobs = await TwoSpellings.MintAsync(4);
        var mallorys = await TwoSpellings.MintAsync(4);
        var forged = bobs.Short + mallorys.Long[mallorys.Short.Length..]; // Bob's hash, Mallory's document
        await w.UpdateAsync(w.Bob, Add(bobs.Long));
        w.Fixture.FakeStore!.ResetCalls();
        w.Fixture.Policy!.Registrations.Clear();

        (await w.UpdateAsync(w.Mallory, Add(forged), Remove(forged))).Should().Equal(Added(forged, ClientError), Removed(forged, ClientError));
        (await w.UpdateAsync(w.Bob, Remove(forged))).Should().Equal(Removed(forged, ClientError));

        w.Fixture.FakeStore.UpdateCalls.Should().BeEmpty();
        w.Fixture.Policy.Registrations.Should().BeEmpty();
        (await w.ListAsync(w.Bob)).Should().Equal(bobs.Long);
    }

    /// <summary>
    /// Residual, pinned (one grant per DID, FR-MED-05): the first grant to register a DID holds it, and
    /// the short spelling is enough for that. A peer that only saw the hash (a key id in an envelope)
    /// can take the DID before its party registers it. A policy that refuses the spellings nobody can
    /// resolve, and so nobody can prove, ends that.
    /// </summary>
    [Theory]
    [InlineData(2, false)]
    [InlineData(2, true)]
    [InlineData(4, false)]
    [InlineData(4, true)]
    public async Task Residual_the_hash_alone_is_enough_to_take_a_free_did_unless_the_policy_refuses_short_spellings(int numalgo, bool v2)
    {
        await using var w = await World.CreateAsync(v2, fakes: true);
        var bobs = await TwoSpellings.MintAsync(numalgo);

        (await w.UpdateAsync(w.Mallory, Add(bobs.Short))).Should().Equal(Added(bobs.Short, Success));
        (await w.UpdateAsync(w.Bob, Add(bobs.Long))).Should().Equal(Added(bobs.Long, ClientError));
        await w.UpdateAsync(w.Mallory, Remove(bobs.Short));

        w.Fixture.Policy!.OnRegister = (_, did, _, _) => new ValueTask<bool>(RecipientDids.Canonicalize(did) != did || !did.StartsWith("did:peer:", StringComparison.Ordinal));
        (await w.UpdateAsync(w.Mallory, Add(bobs.Short))).Should().Equal(Added(bobs.Short, ClientError));
        (await w.UpdateAsync(w.Bob, Add(bobs.Long))).Should().Equal(Added(bobs.Long, Success));
    }

    /// <summary>A mediator with Bob and Mallory enrolled, spoken to in one version of the protocol.</summary>
    private sealed class World : IAsyncDisposable
    {
        private readonly bool _v2;
        private readonly string _mediator;

        private World(HandlerFixture fixture, bool v2, string mediator, string bob, string mallory)
        {
            Fixture = fixture;
            _v2 = v2;
            _mediator = mediator;
            Bob = bob;
            Mallory = mallory;
        }

        public HandlerFixture Fixture { get; }
        public string Bob { get; }
        public string Mallory { get; }

        public static async Task<World> CreateAsync(bool v2, TwoSpellings? mediator = null, Action<CoordinateMediationOptions>? configure = null, bool fakes = false)
        {
            var fixture = HandlerFixture.Create(configure, fakeStore: fakes, fakePolicy: fakes);
            foreach (var jwk in mediator?.LongKeys ?? [])
                fixture.Host.Secrets.Add(jwk);
            var mediatorDid = mediator?.Long ?? (await fixture.NewPeerAsync()).Did;
            var world = new World(fixture, v2, mediatorDid, (await fixture.NewPeerAsync()).Did, (await fixture.NewPeerAsync()).Did);
            foreach (var peer in new[] { world.Bob, world.Mallory })
            {
                if (v2)
                    await fixture.Enrol20Async(peer, mediatorDid);
                else
                    await fixture.EnrolAsync(peer, mediatorDid);
            }
            return world;
        }

        public Task<IReadOnlyList<RecipientUpdateResult>> UpdateAsync(string peer, params RecipientUpdate[] updates)
            => _v2 ? Fixture.Update20Async(peer, _mediator, updates) : Fixture.UpdateAsync(peer, _mediator, updates);

        public async Task<IReadOnlyList<string>> ListAsync(string peer)
            => _v2 ? (await Fixture.Query20Async(peer, _mediator)).Keys : (await Fixture.QueryAsync(peer, _mediator)).Dids;

        public ValueTask DisposeAsync() => Fixture.DisposeAsync();
    }
}
