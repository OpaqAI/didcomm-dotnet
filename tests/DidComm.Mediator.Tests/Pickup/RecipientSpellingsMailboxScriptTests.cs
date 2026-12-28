using System.Globalization;
using AwesomeAssertions;
using DidComm.Mediator.Coordination;
using DidComm.Mediator.Pickup;
using DidComm.Mediator.Tests.Coordination;
using DidComm.Messages;
using DidComm.TestSupport;
using Xunit;

namespace DidComm.Mediator.Tests.Pickup;

/// <summary>
/// Which spelling of a did:peer DID is used, where and when, never changes what a mailbox does
/// (#126, FR-PICK-02, -03, -08, -11, FR-ROUTE-09, -10). One random script of deliveries (due now or
/// later, with and without an expiry), status and delivery requests, acknowledgements, live delivery on
/// and off, purges, removals and new registrations runs four times over the same DIDs, each time
/// with other spellings, and has to give the same transcript.
/// </summary>
public sealed class RecipientSpellingsMailboxScriptTests
{
    [Theory]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    [InlineData(14)]
    [InlineData(15)]
    [InlineData(16)]
    public async Task The_spellings_a_script_uses_do_not_change_its_transcript(int seed)
    {
        var dids = new TwoSpellings[4];
        for (var i = 0; i < dids.Length; i++)
            dids[i] = await TwoSpellings.MintAsync(i % 2 == 0 ? 2 : 4);

        var expected = await RunAsync(seed, i => dids[i].Long);
        expected.Should().Contain(l => l.StartsWith("fetch", StringComparison.Ordinal) && l.Contains("[m", StringComparison.Ordinal), "the script delivers something")
            .And.Contain(l => l.Contains("PushedLive", StringComparison.Ordinal), "and pushes something live");

        var mixed = new Random(seed * 31);
        (await RunAsync(seed, i => dids[i].Short)).Should().Equal(expected);
        for (var run = 0; run < 2; run++)
            (await RunAsync(seed, i => mixed.Next(2) == 0 ? dids[i].Long : dids[i].Short)).Should().Equal(expected);
    }

    private static async Task<List<string>> RunAsync(int seed, Func<int, string> spell)
    {
        var random = new Random(seed);
        var transcript = new List<string>();
        var ids = new Dictionary<string, string>(StringComparer.Ordinal); // the queue's random id → m1, m2, ...
        await using var fixture = PickupFixture.Create(o => (o.MaxQueueMessages, o.MaxStoreMessages) = (12, 20));
        var mediator = (await fixture.NewPeerAsync()).Did;
        var peers = new[] { (await fixture.NewPeerAsync()).Did, (await fixture.NewPeerAsync()).Did };
        var sockets = new PickupFakeSession[2];
        var fetched = new[] { new List<string>(), new List<string>() };
        for (var p = 0; p < 2; p++)
        {
            await fixture.EnrolAsync(peers[p], mediator, spell(2 * p), spell(2 * p + 1));
            sockets[p] = fixture.Session(peers[p], mediator, live: true);
        }

        for (var step = 0; step < 250; step++)
        {
            var p = random.Next(2);
            var r = random.Next(4); // sometimes a DID of the other peer
            var filter = random.Next(3) == 0 ? null : spell(r);
            var v4 = random.Next(2) == 0;
            switch (random.Next(20))
            {
                case < 7:
                {
                    var now = fixture.Clock.Now;
                    var options = new PickupDeliveryOptions(
                        random.Next(3) == 0 ? now.AddSeconds(random.Next(1, 400)) : null,
                        random.Next(3) == 0 ? now.AddSeconds(random.Next(60, 600)).ToUnixTimeSeconds() : null);
                    var result = await fixture.Queue.DeliverAsync(spell(r), PickupFixture.Payload(random.Next(100, 300), (byte)step), options);
                    if (result.MessageId is { } id)
                        ids.Add(id, "m" + (ids.Count + 1).ToString(CultureInfo.InvariantCulture));
                    transcript.Add($"deliver to {r}: {result.Outcome} {Name(result.MessageId)} for {Array.IndexOf(peers, result.GrantPeerDid)}");
                    break;
                }
                case < 10:
                {
                    var request = v4 ? MessagePickup40.CreateStatusRequest(peers[p], mediator, filter) : MessagePickup.CreateStatusRequest(peers[p], mediator, filter);
                    transcript.Add($"status {p} of {(filter is null ? "all" : r)}: {StatusOf((await fixture.SendAsync(request, mediator)).Reply!, filter)}");
                    break;
                }
                case < 14:
                {
                    var limit = random.Next(1, 4);
                    var http = fixture.Session(peers[p], mediator);
                    var request = v4 ? MessagePickup40.CreateDeliveryRequest(peers[p], mediator, limit, filter) : MessagePickup.CreateDeliveryRequest(peers[p], mediator, limit, filter);
                    var reply = (await fixture.SendAsync(request, mediator, http)).Reply ?? http.Sent.Single();
                    if (MessagesOf(reply, filter) is { } messages)
                    {
                        fetched[p].AddRange(messages);
                        transcript.Add($"fetch {p} of {(filter is null ? "all" : r)}: [{string.Join(' ', messages.Select(Name))}]");
                    }
                    else
                    {
                        transcript.Add($"fetch {p} of {(filter is null ? "all" : r)}: {StatusOf(reply, filter)}");
                    }
                    break;
                }
                case < 16:
                {
                    var some = fetched[p].Concat(sockets[p].Sent.SelectMany(m => MessagesOf(m, null) ?? [])).Distinct().Where(_ => random.Next(2) == 0).ToArray();
                    if (some.Length == 0)
                        break;
                    await fixture.SendAsync(MessagePickup.CreateMessagesReceived(peers[p], mediator, some), mediator);
                    transcript.Add($"ack {p}: {string.Join(' ', some.Select(Name))}; left {fixture.Memory.MessageCount}");
                    break;
                }
                case 16:
                {
                    var on = random.Next(3) > 0;
                    var reply = (await fixture.SendAsync(MessagePickup.CreateLiveDeliveryChange(peers[p], mediator, on), mediator, sockets[p])).Reply!;
                    transcript.Add($"live {p} {on}: {StatusOf(reply, null)}");
                    break;
                }
                case 17:
                {
                    var action = random.Next(3) == 0 ? RecipientUpdateAction.Remove : RecipientUpdateAction.Add;
                    var outcome = await fixture.Host.Store.UpdateRecipientsAsync(peers[p], new[] { new RecipientChange(spell(r), action) }, default);
                    transcript.Add($"{action} {r} by {p}: {outcome[0]}");
                    break;
                }
                case 18:
                    if (random.Next(4) == 0)
                        transcript.Add($"purge {r} of {p}: {await fixture.Memory.PurgeRecipientAsync(peers[p], spell(r), default)}");
                    break;
                default:
                    fixture.Clock.Advance(TimeSpan.FromSeconds(random.Next(1, 120)));
                    break;
            }
            transcript.Add($"  pushed {string.Join('/', sockets.Select(s => string.Join(' ', s.Sent.SelectMany(m => MessagesOf(m, null) ?? []).Select(Name))))}; held {fixture.Memory.MessageCount}");
        }

        // Nothing is left under any spelling once both grants are gone.
        foreach (var peer in peers)
            transcript.Add($"revoke: {await fixture.Queue.RevokeAndPurgeAsync(peer)}");
        fixture.Memory.MessageCount.Should().Be(0);
        ((InMemoryMediationStore)fixture.Host.Store).RecipientCount.Should().Be(0);
        return transcript;

        string Name(string? id) => id is null ? "-" : ids.GetValueOrDefault(id, "?");
    }

    // The answer repeats the spelling of this request, whichever that was; the rest must not depend on it.
    private static string StatusOf(Message reply, string? filter)
    {
        if (MessagePickup40.TryParseStatus(reply, out var status40))
        {
            status40.RecipientDid.Should().Be(filter);
            return (status40 with { RecipientDid = null }).ToString();
        }
        MessagePickup.TryParseStatus(reply, out var status).Should().BeTrue();
        status!.RecipientDid.Should().Be(filter);
        return (status with { RecipientDid = null }).ToString();
    }

    private static string[]? MessagesOf(Message reply, string? filter)
    {
        if (!MessagePickup40.TryParseDelivery(reply, out var messages, out var echo) && !MessagePickup.TryParseDelivery(reply, out messages, out echo))
            return null;
        echo.Should().Be(filter);
        return messages.Select(m => m.Id).ToArray();
    }
}
