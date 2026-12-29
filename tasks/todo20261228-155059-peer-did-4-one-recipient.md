# Plan: the spellings of one did:peer DID are one recipient (#126)

Issue: https://github.com/OpaqAI/didcomm-dotnet/issues/126. Part of #88 (release 2.0.0).
Branch `fix/peer-did-4-one-recipient-126`, base `f2cb596`.

**Status: approved, being built.** The owner's literal words, relayed by the coordinator: "D3. Option 2".
The question put to the owner said that the plan "makes the post office treat both versions as the same
person. That covers the did:peer:4 type and needs your approval", and for did:peer:3: "Option 2: link
those names too. Bob gets that mail, but it's a much bigger change." The coordinator reads that as
approval of this plan (recipient DIDs only) with option 2 for did:peer:3. That reading is the
coordinator's, not the owner's words. Sections 3 to 6 were reworked for option 2 after the approval.

## 1. What is wrong

Two did:peer methods give one party two spellings:

| | Long | Short |
|---|---|---|
| did:peer:4 | `did:peer:4{hash}:{encoded document}` | `did:peer:4{hash}` |
| did:peer:2 and 3 | `did:peer:2.{keys and services}` | `did:peer:3{hash}` |

The hash is computed from the long spelling, so anyone who knows the long one can compute the short
one. The mediator compares recipient DIDs as exact strings, so it sees two recipients. Printed by
uncommitted tests on `f2cb596`:

| Case | What it printed |
|---|---|
| Bob adds his long did:peer:4, Mallory adds Bob's short form (CM 3.0 and 2.0) | `Success`, `Success` |
| Then a forward with Bob's short form in `next` | `Queued`; Bob fetched 0, Mallory 1 |
| The same forward when nobody registered the short form | `Dropped-Unknown` |
| One grant adds both forms, then removes the short one | 2 listed, then 1 |
| The mediator is a did:peer:4 and Mallory adds the mediator's own DID | long `ClientError`, short `Success` |
| Pickup status for one message queued under the long form | by long 1, by short 0 |
| Bob adds his did:peer:2, Mallory adds the did:peer:3 of it | `Success`, `Success` |

What this does not change: with this library's default resolver, Bob's wallet can't open a message
that was *encrypted* to a short spelling, because the resolver can't resolve it. Such a message now
waits in Bob's mailbox instead of a stranger's.

## 2. Two identities, one of them converted

| | The peer | A recipient |
|---|---|---|
| What it is | the DID that authenticated a request | a DID that peer registers |
| Where it is used | grants, mailboxes, sessions, live push, push workers, endpoint directory, revoke and purge | registration, own-DID guard, forward `next`, pickup `recipient_did`, the queued record's `RecipientDid` |
| Can a stranger use the other spelling? | no, a key proves it | yes, that is the defect |
| This plan | **stays the exact string** | **compared by its canonical form** |

## 3. Design

- [x] New internal `CanonicalDid` in `DidComm.Core/Consistency`, next to `DidSubject`. The canonical form is:
  - of a did:peer:2: its did:peer:3;
  - of a did:peer:4 long form whose hash matches its document: the short form;
  - of a did:peer:4 long form whose hash does not match: none. Nobody can resolve it (did:peer spec,
    numalgo 4, "Resolving a DID", long form, step 2: "Verify the hash");
  - of anything else, a did:peer:3 and a did:peer:4 short form included: the DID itself. So applying it
    twice gives the same result.
- [x] did:peer:3 is the prefix `did:peer:3` plus the SHA-256 multihash, base58btc, of the did:peer:2
  without its `did:peer:2` prefix (did:peer spec, "Method 3"). One step of the spec says "SHA-256
  hash" and its example says "multi-hash". We follow the example, pinned by a test:
  `did:peer:3zQmS19jtYDvGtKVrJhQnRFpBQAx3pJ9omx2HpNrcXFuRCz9`.
- [x] The hash is `SHA256.HashData` plus `Multihash.EncodeBase58Btc` from NetCid. NetDid 5.0.0 has no public
  conversion for either method.
- [x] A DID without a canonical form is refused as a value that isn't a bare DID is refused today:
  `client_error` on add and remove, dropped as `next`, an empty status as a pickup filter. Such a
  filter must never be read as "no filter".
- [x] **Nothing on the wire changes to a canonical form.** Update results, `status` and `delivery` echo the
  request (Pickup 3.0 L116 and 4.0 L168 require "the matching value"). `recipient` and `keylist` list
  the spelling that was registered. Resolvers get the string as sent.
- [x] Adding the other spelling to the same grant is `no_change`. A remove by either spelling removes it.
- [x] Cost: the length bound first, then one SHA-256 over the value sent for each conversion, before any
  lookup. The work never depends on whether the DID is registered. did:peer:2 is the common case, so
  nearly every forward now pays this; it is measured against the base before the PR.

## 4. Every recipient site

Line numbers are at `f2cb596`. 10 existing source files change, 3 are new.

| File | Lines | Change |
|---|---|---|
| `Core/Protocols/Routing/ForwardHandler.cs` | 899-900 | "addressed to this mediator itself" (a) |
| `Core/Protocols/Routing/InMemoryForwardRecipientRegistry.cs` | 26, 35, 46 | register, unregister, lookup |
| `Core/Facade/DidCommClient.Mediated.cs` | 358-361 | the wallet's copy of rule (a) (b) |
| `Mediator/Coordination/MediationCoordinator.cs` | 182-217, 248, 332, 345 | add, remove, own-DID guard (`localDid` included), echo |
| `Mediator/Coordination/MediationForwardRecipientRegistry.cs` | 21-24 | `next` against the grants |
| `Mediator/Coordination/IMediationStore.cs` | 64 | takes `RecipientChange` |
| `Mediator/Coordination/InMemoryMediationStore.cs` | 109, 118-147, 184, 200 | owners by canonical form, listing as registered; a revoke frees the DIDs by canonical form |
| `Mediator/Pickup/PickupCoordinator.cs` | 256-257, 286-296, 432-450, 471, 986-998 | filter and queued record; the echo as sent |
| `Mediator/Pickup/InMemoryMessageStore.cs` | 104, 166, 356, 394 | every recipient argument |
| `Mediator.Client/Client/PickupClient.cs` | 1103 | the filter against the key that opened the message (c) |
| new `Core/Consistency/CanonicalDid.cs`, `Mediator/Coordination/RecipientChange.cs`, `Mediator/Coordination/RecipientDids.cs` | | |

(a), (b) and (c) are outside the mediator's own registration. Left exact, each loses a message with the
default resolver. Printed with did:peer:4:

| Site | Left exact | Changed |
|---|---|---|
| (a) A forward to the mediator, its own short spelling in `next` | `Dropped-Unknown`, Bob fetched 0 | `Queued`, Bob fetched 1 |
| (b) A re-wrapped layer that names the wallet's short spelling in `next` | a failed item that can't be opened | opened |
| (c) The wallet fetches by its short spelling, the message was encrypted to its long one | a failed item, "is for another of your DIDs"; a host that acknowledges its failed items deletes the message | opened |

### Stays exact

| Site | Reason |
|---|---|
| Everything keyed by the peer: grants, mailboxes, the return-route session registry and checks, the AspNetCore socket pair and session packing, live push, `PushDispatcher`, `IRecipientEndpointDirectory`, revoke | the peer DID, proven by a key |
| Client: matching an answer to its request, live stream, `NegotiatedVersionCache`, the mailbox key of `DuplicateFilter` | can't differ with the default resolver: a call to or from a short spelling throws `DidResolutionException` before anything is sent. (This row named all of `DuplicateFilter`. Its message key also holds the DID that opened the message, and that one changes: section 11.) |
| Client: the `to` check | only logs a warning |
| `ForwardProcessor` 251, the per-recipient routing keys | host code gets the DID as sent (section 5). The library's own two providers ignore it |
| Re-wrapping by a mediator | the layer names the same spelling as the key id |
| FR-CONSIST checks, replay guard | values inside one message; published behaviour |
| The echo checks in `DeliveryReader` and `CoordinateMediationWire` | the echo must be the request's own value |

## 5. What host code receives

| Interface | Receives | Why |
|---|---|---|
| `IMediationStore`, `IMessageStore` | the canonical form; a registration also carries the DID as sent | a store keeps "compare ordinally, parse nothing" |
| `IMediationPolicy.MayRegisterAsync` | the DID as sent, as today | see below |
| `IForwardRecipientRegistry`, `IRecipientRoutingKeyProvider`, `IForwardSink` (`NextHop`) | the DID as sent, as today | a host that configured a did:peer:2 would never match a did:peer:3 |
| `IRecipientEndpointDirectory` | the peer DID, as authenticated | not a recipient DID |

**The in-memory stores and registry convert recipient arguments themselves**, so a direct call with any
spelling works. A long did:peer:4 with a wrong hash is an `ArgumentException` in a store call.
Refusing instead, as the first version did, broke more than 1200 of the 6767 mediator tests on a
prototype; converting broke 14, all of which check which DID a fake store was handed.

**A database store holds the did:peer:3 of a did:peer:2 recipient, and the short form of a did:peer:4**, in
its unique column and in each queued message's `RecipientDid`. It holds the registered spelling only
to list it. 2.0.0 fixes this: another choice later is a data migration.

**Why the policy gets the DID as sent and not the canonical form.** The version before option 2 gave it
the canonical form. With did:peer:2 that would break the common host:

| Host rule, written with a did:peer:2 | Given the canonical form | Given the DID as sent |
|---|---|---|
| allow-list, compared as strings | refuses everyone | works; the other spelling is refused |
| deny-list, compared as strings | **never matches** | matches; the other spelling gets past |
| proof of control, resolves the DID | can't resolve a did:peer:3 | works |

Both lists are right for every spelling only when both sides are converted, so hosts need the method
below whatever the policy gets.

## 6. Public API

**Published packages (1.5.1): no public API or behaviour change.** What changes in Core was added after
1.5.1. `DidComm.Core` gets a direct reference to NetCid 1.7.0, the version NetDid.Core 5.0.0
requires, so its nuspec lists one more dependency.

**`DidComm.Mediator` (unpublished, first ships in 2.0.0):**

- [x] new `RecipientChange(string did, RecipientUpdateAction action)` with `RecipientDid` (canonical), `SentAs` and
  `Action`. It computes the canonical form itself, so the two can't disagree.
- [x] `IMediationStore.UpdateRecipientsAsync` takes `IReadOnlyList<RecipientChange>`.
- [x] new `RecipientDids.Canonicalize(string didOrDidUrl)`: the canonical form, or `null`. Called `KeyOf` in an
  earlier version; "recipient key" already means a cryptographic key in DIDComm.

It is one method because `RecipientChange` for the policy would not do: a deny-list entry written as a
did:peer:2 has to be converted too. It sits in `DidComm.Mediator`, not in Core, because Core is
published. A routing-only host that uses Core alone and keeps its own table of recipients can
reference `DidComm.Mediator` for it.

## 7. The limit that follows

A peer that enrolls with its long spelling and later authenticates with its short one is a different
peer to the mediator. Documented, not changed. Printed with did:peer:4:

- **Default resolver:** a short-form sender can't authenticate at all. Every request got HTTP 400 and
  changed nothing.
- **A host resolver that knows both forms:**

| The peer asks by its short form | It gets |
|---|---|
| `recipient-query` | an empty list |
| `status-request`, with or without its long form as the filter | `message_count` 0 |
| `delivery-request` | a `status` with `message_count` 0 |
| remove its long form | `client_error` |
| add its short form | `client_error` (its own first grant holds it) |
| `mediate-request` | a second, separate grant |
| `mediate-request` on a WebSocket that the long form opened | a second grant, but no answer on that socket within 3 s |

Nothing is lost: the waiting message is still there for the long form. The rule for a wallet: keep
authenticating with the DID you enrolled with.

## 8. Tests, samples and docs

Both methods (did:peer:4, did:peer:2 with 3) in every row where they can differ.

| # | Test proves | Mutation that turns it red |
|---|---|---|
| 1 | `CanonicalDid`: the spec's examples of both methods give the stated short DIDs; a changed document, and Bob's hash with Mallory's document, have none; a DID URL gives its DID's; an over-long value has none; other methods are unchanged; twice is the same as once | skip the hash comparison; hash with the prefix |
| 2 | Mallory adding the other spelling of Bob's DID is `client_error`, both ways round, CM 3.0 and 2.0 | store the DID as sent |
| 3 | A forward to Bob's short spelling is queued for Bob, with `AddMediator` and with the routing-only mediator | the exact string in either registry |
| 4 | One grant, both spellings: `Success`, `NoChange`, one entry, listed as registered; a remove by the other spelling empties it | list the canonical form |
| 5 | The mediator refuses both spellings of its own DID | leave `localDid` unconverted |
| 6 | Pickup status and delivery by either spelling find the message and echo the request's spelling, 3.0 and 4.0; a filter with a wrong hash answers 0 while other messages wait | echo the canonical form; read a filter without one as no filter |
| 7 | A revoke by the long peer DID ends the grant, empties the mailbox, and another peer can then register either spelling | free the DIDs by listed spelling |
| 8 | A peer enrolled by its long spelling: live push arrives and opens, its endpoint-directory entry is found | convert the peer DID |
| 9 | Section 7, with both resolvers | convert the peer DID |
| 10 | Sites (a) and (b) | the exact string on one side |
| 11 | Site (c): opened, not a failed item; a message opened by another DID's key still fails | the exact string; always answer true |
| 12 | Direct calls to the in-memory stores and registry work with every spelling, and refuse a wrong hash | remove one conversion |
| 13 | Strict fakes of both stores: over every request type each recipient DID they get is canonical and each peer DID is as authenticated; the policy, the registry and the routing-key provider get the DID as sent | drop any one conversion |

- [x] `A_long_form_whose_hash_does_not_match_its_document_never_takes_bobs_did` keeps its guard and also
  asserts that the short form belongs to Bob.
- [x] The existing forward lookup and timing tests pass unchanged.
- [x] A cookbook section shows a correct allow-list and deny-list for recipient DIDs, and a store over a
  table with a unique column. Samples 04 and 11: direct store calls use `RecipientChange`; sample 04's
  relay sink looks up its inbox table by canonical form.
- [x] PRD: §4.3 defines the canonical recipient DID next to `DidSubjectOf`; FR-ROUTE-06, FR-ROUTE-11, FR-MED-05,
  FR-MED-08, FR-MED-10, FR-PICK-02, FR-PICK-03 and FR-PICK-11 use it; FR-MED-05 states the limit of
  section 7 and what a store holds.
- [x] `docs/codebase-architecture.md`: the same in the routing, coordination, pickup and client parts.
- [x] XML docs: the interfaces of section 5, `QueuedMessage`, `RecipientPage`, `MessagePickupQueue`.
- [x] CHANGELOG: one entry under `## [Unreleased]`.
- [x] Full local gate, one QA pass, one adversarial pass, then the PR.

Out of scope: resolving short spellings in the default resolver; `src/DidComm.Transports.*`; #127, #128.

## 9. Considered: convert peer DIDs too

- **Adds:** a peer that uses both spellings behind its host's own resolver has one grant and one mailbox.
- **Costs:** about ten more source files, among them the session registry, the return-route checks and
  the AspNetCore socket and packing code; and a new risk. If a host's resolver answers short forms
  without having checked the long form's hash, a forged long form would sign in as the real owner.
- **In its favour:** it changes what a store holds for a peer. That is cheap now and needs a data
  migration after 2.0.0.

Not done, the coordinator's call: a peer's spelling can't be taken over by someone else, so the defect
isn't there.

## 10. Review

The full local gate passes on the commit before this one, which differs from it only in this file: Release
build with warnings as errors, the full test suite, and `dotnet pack` with package validation against 1.5.1.

**Different from the plan**

- `RecipientChange`'s constructor refuses a value that is not a bare DID. Converting `did:peer:2…#key-1`
  as it stands would hash the fragment too and give a did:peer:3 that names nobody.
- `CanonicalDid.OfSubject` checks the length itself (4096 characters), so no caller can forget it.
- A pickup filter is a type of its own (`PickupFilter`). It throws if a filter that names nobody is about
  to reach a store, where `null` means the whole queue.
- `coverage-allowlist.json` loses its entry for `RecipientPage`: the cookbook's table store now builds one,
  and the coverage test asks for the entry to go.

**What the plan had wrong or left out**

- Mutation 3 (the exact string in the mediation registry) stays green over the in-memory store, because
  that store converts too. Tests 3 and 13 therefore run over stores that compare ordinally, as a table does.
- A mediator that re-wraps (`RewrapMode.ReanoncryptToNext`) resolves `next` as it was sent, so with the
  default resolver it still drops a forward to a short spelling. That was so before; it is now documented
  (PRD FR-ROUTE-06) and pinned by a test. Closing it would mean re-wrapping for the registered spelling.

**Mutations.** 35 mutations, 39 runs (four of them against two test projects), each red. They cover every row of section 8.

**QA pass.** No functional defect. Five findings, all about what the docs tell a host, all fixed here:

- Four texts told a host with its own recipient registry to ask the grant store, and not that it has to
  convert the DID first. Without that the store finds nothing and the forward is dropped. The interface's
  docs, two start-up errors and the coordination options now name `RecipientDids.Canonicalize`.
- `Canonicalize`'s docs left out its length bound; the stores' docs left out when they throw; the PRD
  said too much about what happens before a policy call; the CHANGELOG called NetCid 1.7.0 already present
  without saying that the package now names it.

**Adversarial pass.** Its two targets held: no two different DIDs got one canonical form (near misses of
both spellings, changed character by character), and nobody could take, read, list or remove a DID that
another wallet had registered. What it did find:

- **A record that a host wrote itself was deleted at pickup** when its recipient DID was in the long
  spelling: the check that a stored message still belongs to a registered DID looked it up as written.
  Fixed; `A_stored_record_is_never_removed_for_the_spelling_of_its_did` fails without the fix.
- **The hash alone is now enough to register a DID that nobody holds yet.** This follows from one recipient
  for both spellings: before, the short one did not take the long one. Kept, because first come, first
  served is the rule, and written down in the PRD (DD-14) and the policy docs. A policy that asks for proof
  of control refuses the short spelling, since the default resolver can't resolve it. Pinned by
  `Residual_the_hash_alone_is_enough_to_take_a_free_did_unless_the_policy_refuses_short_spellings`.
- **A policy that reserves a DID for one peer and compares it as text** can now lock that peer out.
  In the policy docs, with the conversion that avoids it.
- **`remove` after `add` in one update, each with its own spelling,** leaves neither, as the order says. In
  the CHANGELOG for wallet authors.
- A host's `IRecipientRoutingKeyProvider` that compares as text finds no extra keys for the other spelling:
  already in that interface's docs.

**Not covered:** a real SQL store or a case-insensitive collation, and load over real sockets.

## 11. First review round

The review of `091e109` asked for one fix before merging and named three smaller points. All four were
right, and all are fixed.

- [x] **One message could reach the application twice.** `PickupClient.IsFor` accepts either spelling, and
  `DuplicateFilter.KeyOf` hashed the decrypting DID as written, so the copies a sender encrypted to each
  spelling were two messages. The key now holds the canonical form. A DID without one is keyed as it is
  written; a key id that is no DID is keyed by itself, where it used to share an empty value. The live
  stream uses the same key and had the same gap.
  Section 4 had listed the class as staying exact, with a reason that fits only its other key.
- [x] **`RecipientChange` accepted an undefined action,** and the store added the DID. The constructor refuses
  it. `RecipientUpdate` needs no change: `MediationClient`, the message builders and the wire parser each
  refuse an undefined action already, so neither a store nor the wire can act on one.
- [x] **PRD §14.2 II** deletes the caller's own row for `Remove`, and an entry of the deny-list that names
  nobody is a configuration error.
- [x] **Cookbook II** says that the number of lookups is fixed, and leaves time to a measurement of the real
  store. Two more texts of this PR made the same promise and no longer do: the list comparison in the same
  section, and the remarks of `InMemoryForwardRecipientRegistry`.

**Where else a recipient DID could meet a key by exact spelling.** Every dictionary, set, hash, limit and
exact DID comparison in the client, the mediator and the parts of Core they use, read one by one:

| Place | Keyed by | Compared | Why |
|---|---|---|---|
| Client: `DuplicateFilter.KeyOf` (memory between fetches, repeats in one batch, live stream) | sender, **decrypting DID**, message id | canonical, **changed now** | the finding |
| Client: `DuplicateFilter.InMailbox` | the wallet's own `from` | exact | the DID it signs in with; its other spelling is another mailbox |
| Client: `SlowMemory` (messages that did not open) | mediator, `from`, attachment id | exact | holds no recipient DID; the id is the mediator's and opaque |
| Client: `UnpackReservations`, `SenderPartition` | mediator, `from`, sender's DID | exact | a sender by two spellings gets two shares, as one with two DIDs does; the limit for the whole container holds |
| Client: ids held and drained by `LiveDeliveryStream` | attachment id | exact | opaque |
| Client: open requests, live registrations, version cache | message id; mediator and `from` | exact | peers, proven by a key |
| Client: echo checks of pickup and update answers | the spelling the request carried | exact | the answer has to repeat it |
| Mediator: owners and limits in `InMemoryMediationStore` | recipient DID | canonical | converted since the first version |
| Mediator: records and filter in `InMemoryMessageStore` | recipient DID | canonical | the same; its limits are per mailbox and for the store, none per recipient |
| Mediator: grants, mailboxes, sessions, push queue and pauses, endpoint directory | the peer's DID | exact | proven by a key |
| Mediator: replay guard | sender's DID, message id | exact | holds no recipient DID |
| Mediator: live-delivery marks | session, sequence number | - | holds no DID |
| Mediator: `RecipientPage` | nothing; a list of the DIDs as sent | - | only shown; a recipient is listed once because the store holds it once |
| Mediator: `DropUnregisteredAsync`'s sets | a record's DID as stored | exact | only groups the records of one batch; each is converted before it is looked up |
| Mediator: check of a leased batch | the filter and the records' DIDs | exact | the store was asked in canonical form and stores that form; a batch that breaks this is refused and stays queued |
| Mediator: its own routing DIDs | as configured | exact | they are published and resolved; the check for its own DIDs converts both sides |
| Mediator: forward queue | count and bytes of the whole queue | - | holds no DID |
| Core: `OwnIdentifiers` | `to` with the configured DIDs | exact | a published check that only informs and refuses nothing; list both spellings |
| Core: "all recipients name one DID" when packing | the sender's list | exact | published; naming both spellings in one forwarded message is an error, as before |

**Tests, each with a mutation that turns it red** (run in a copy, with an unmutated control run that is green):

| Test | Mutation |
|---|---|
| `PickupClientRecipientSpellingsTests.One_message_encrypted_to_each_spelling_is_returned_once`: both DID pairs, the filter long, short or none, either order, one fetch or two | the decrypting DID as written |
| `...One_message_encrypted_to_each_spelling_is_yielded_once_by_a_live_stream` | the same |
| `...The_same_message_to_two_dids_of_the_wallet_is_two_items` | leave the decrypting DID out of the key |
| `DuplicateFilterTests.Both_spellings_of_the_DID_that_opened_a_message_give_one_key` | the decrypting DID as written |
| `...A_recipient_without_a_canonical_form_keeps_a_key_of_its_own` | an empty value, or the key id, as the fallback |
| `...The_sender_and_the_mailbox_stay_exact_and_an_anonymous_message_stays_its_bytes` | the sender, the mailbox or the anonymous message by canonical DID |
| `RecipientDidsTests.A_change_with_an_action_the_protocol_does_not_define_is_refused_and_registers_nothing` | no check in the constructor |

The tests for the first and the last point also failed on `091e109`, before the fix.
