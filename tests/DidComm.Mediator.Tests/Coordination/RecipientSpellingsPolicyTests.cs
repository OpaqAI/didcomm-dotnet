using AwesomeAssertions;
using DidComm.Mediator.Coordination;
using DidComm.TestSupport;
using Xunit;
using static DidComm.Mediator.Tests.Coordination.HandlerMessages;

namespace DidComm.Mediator.Tests.Coordination;

/// <summary>
/// A host's list of recipient DIDs behind <see cref="IMediationPolicy.MayRegisterAsync"/> (#126,
/// FR-MED-05). The policy gets each DID as the peer spelled it, and the peer chooses the spelling.
/// </summary>
public sealed class RecipientSpellingsPolicyTests
{
    private const RecipientUpdateOutcome Success = RecipientUpdateOutcome.Success;
    private const RecipientUpdateOutcome ClientError = RecipientUpdateOutcome.ClientError;

    [Theory]
    [InlineData(2, true, false)]
    [InlineData(2, false, true)]
    [InlineData(4, true, true)]
    [InlineData(4, false, false)]
    public async Task A_list_that_converts_both_sides_decides_alike_for_both_spellings(int numalgo, bool listsLong, bool v2)
    {
        var (listed, unlisted) = (await TwoSpellings.MintAsync(numalgo), await TwoSpellings.MintAsync(numalgo));
        var list = new HashSet<string?>(StringComparer.Ordinal) { RecipientDids.Canonicalize(listsLong ? listed.Long : listed.Short) };

        foreach (var allows in new[] { true, false })
        {
            foreach (var sendsLong in new[] { true, false })
            {
                await using var fixture = HandlerFixture.Create(fakePolicy: true);
                fixture.Policy!.OnRegister = (_, did, _, _) => new(list.Contains(RecipientDids.Canonicalize(did)) == allows);
                var mediator = (await fixture.NewPeerAsync()).Did;
                var bob = (await fixture.NewPeerAsync()).Did;
                await fixture.EnrolAsync(bob, mediator);
                var (onList, offList) = sendsLong ? (listed.Long, unlisted.Long) : (listed.Short, unlisted.Short);

                var updates = new[] { Add(onList), Add(offList) };
                var results = v2 ? await fixture.Update20Async(bob, mediator, updates) : await fixture.UpdateAsync(bob, mediator, updates);

                results.Should().Equal(Added(onList, allows ? Success : ClientError), Added(offList, allows ? ClientError : Success));
                fixture.Policy.Registrations.Select(r => r.RecipientDid).Should().Equal(onList, offList);
                (await fixture.RegisteredAsync(bob)).Should().Equal(allows ? onList : offList);
            }
        }
    }
}
