# One circuit breaker per destination in the HTTP transport (#131, epic #88)

Status: **approved by the owner on 2026-12-28** ("plan for #131 approved"). The key was **changed by the
owner the same day**, after the adversarial pass: one breaker per endpoint address, not per server. See
"The key was changed". The text below describes the changed design.

## What is wrong

`HttpDidCommTransport` builds one Polly pipeline (retry, circuit breaker, timeout) in its constructor
and sends everything through it. The transport is a singleton, so all destinations share one breaker.
The breaker opens when at least `CircuitBreakerFailureThreshold` (5) attempts were made within
`CircuitBreakerOpenDuration` (30 s) and all of them failed. While it is open, every send fails at once,
whatever its destination.

**Reproduced on `f2cb596`** with real sockets and a scratch program (not committed): two sends to a
peer, then one to a healthy mediator that answers 202.

| The peer | Send 1 to the peer | Send 2 to the peer | Send to the healthy mediator |
|---|---|---|---|
| refuses connections, all defaults | `HttpRequestException` after 4398 ms | `BrokenCircuitException` after 775 ms | `BrokenCircuitException` after 0 ms; the mediator received 0 requests |
| answers 503, 1 ms retry delay | `TransportException` (503) | `BrokenCircuitException` | `BrokenCircuitException` after 0 ms; the mediator received 0 requests |

The options' docs say "consecutive failures". That is not what the code does, see above.

## Design

1. **A small bounded table of pipelines, one per destination**, in a new internal type
   `HttpDestinationPipelines`. Each hop of `SendAsync` asks it for the pipeline of the URI that hop
   goes to. Retry and timeout hold no state, so the whole pipeline is per destination and its order
   does not change.
   - Polly 8.9.1 has nothing that fits: `ResiliencePipelineRegistry` never removes an entry and has no
     bound, and there is no partitioned breaker.
   - The pipeline's builder is made and checked once, in the constructor, and `Build()` is called for
     each new destination. So options Polly rejects still fail in the constructor, and changing the
     options object later does not give new destinations other settings.
2. **The key is the endpoint address as `HttpClient` requests it**: scheme, host, port, path and query
   (`Uri.Scheme`, `Uri.IdnHost`, `Uri.Port`, `Uri.PathAndQuery`). Spellings that make the same request
   share a breaker; any other spelling gets its own.
   - Same breaker: letter case of scheme and host, `:443` on https, user info, a fragment, `/a/../inbox`
     and `/inbox`, `bücher.example` and `xn--bcher-kva.example`, `2130706433` and `127.0.0.1`, long and
     short IPv6.
   - Own breaker: another path (also in letter case only) or query, another port, http against https, and
     **a trailing dot on the host**. `HttpClient` sends
     `Host: example.com.` for the dotted form, on another connection. If the two were merged, a
     stranger could publish the dotted form of somebody else's server, and wherever that server fails
     on such a `Host` the failures would block the real name. A separate breaker costs one entry.
   - A name and its address, or two names of one server, are different destinations.
   - A host no server can have (longer than 255 characters, or one `IdnHost` cannot map) gets a
     pipeline that is not stored: retry and timeout work, nothing is remembered, and the send fails
     with the error it fails with today.
   - So does an address whose path and query are longer than 2,048 characters: a stranger chooses that
     text, and the table keeps it. Such an address is only ever tried, never blocked.
3. **Bounded in count: 256 destinations, least recently used forgotten first.** Lookup, build and
   removal happen under one lock, so two first sends to one destination get the same breaker. A send in
   flight finishes on the pipeline it holds, even if its entry was removed meanwhile.
   - Being forgotten closes a breaker early. It never blocks a send. Whoever makes this host send to 256
     other addresses gains that a dead peer is tried up to 5 more times.
   - Open breakers are not spared: a stranger could otherwise fill the table with dead hosts.
4. **Bounded in bytes: the breaker sees only the status of a failed answer.** Polly's breaker keeps its
   last failed response until the next failure, and that response holds the request, payload included,
   and all headers. With one breaker that was one message. With one per destination it would be one per
   destination. So an answer of 400 or above is replaced, inside the attempt, by a new response with
   only its status code and reason phrase, which is all `SendAsync` reads of it.

   | Kept per breaker, measured with a scratch program | As received | Status only |
   |---|---|---|
   | 503 to a 100 kB payload | 105 kB | 6 kB |
   | 503 with 60 kB of tiny headers | 1,025 kB | 6 kB |
   | 503 with a 60 kB reason phrase | 127 kB | 126 kB |
   | an answer that is not HTTP (its text is in the exception's message) | 130 kB | 135 kB |
   | a refused connection (the payload's size makes no difference) | 16 kB | unchanged |
   | a timeout (the payload's size makes no difference) | 43 to 45 kB | unchanged |

   The worst row times 256 is about 35 MB, and needs 256 hostile servers that each send the longest
   first line `HttpClient` accepts. Cutting that text too would change the exception a caller sees, so
   it is left. This row is why the cap is 256 and not 1,024.
5. **Redirects.** A followed 307 uses the breaker of the address it points to.
6. **`TrustedProxy`.** The key is still the destination, not the proxy.
7. **No public API change**: no new option, type or member.

Changed lines outside the new file: in the transport the field, one constructor line and two lines in
`SendAsync`; in the factory the return type (`Create` returns the builder's `Build`) and one doc line.

## What users of `DidComm.Transports.Http` will notice

- A failing peer no longer blocks sends to other destinations.
- On a busy host, the breaker of a failing peer now opens. Before, any success elsewhere kept the one
  breaker closed. Sends to that peer then fail at once instead of being tried each time.
- When this host's network or its `TrustedProxy` is down, sends to each destination take their full
  retry time until that destination's own breaker opens. Before, five failures anywhere made every send
  fail at once.

## The key was changed

The issue asks for a breaker per "scheme + authority", and the approved plan had scheme, host and port. It
named one limit of that key: a stranger who names your mediator's server as their endpoint can open its
breaker for you. It played that limit down with a sentence that was wrong: "Today any failing server of
theirs does that to every destination." **That is true only for a quiet host.** With one breaker for
everything, any success to anybody keeps the breaker closed. On a busy host, a stranger can hardly open
it.

The adversarial pass showed what follows from this, measured with scratch programs (not committed). A
stranger only publishes an address on your mediator's server, or answers 307 to one:

| | `f2cb596` | Key: server | Key: address |
|---|---|---|---|
| Busy host (other sends succeed in between); the stranger's path answers 503 | mediator reached | **mediator blocked** | mediator reached |
| Quiet host; the server is healthy; an address of 2 MB on it, blocked in | 20 of 20 trials | 19 and 20 of 20 | 0 of 20 |
| Quiet host; the server is healthy; a 307 to a 20 kB path on it, 1 MB payload, blocked in | 0 of 20 | 10 and 11 of 20 | 0 of 20 |

In the last two rows the server does nothing wrong. It cuts the connection on an over-long request line,
and this side counts that as a failure. The 307 row is 0 on `f2cb596` because the stranger's own answer
counts as a success there. So the approved key was better than before for a quiet host whose peers fail,
and **worse than before in rows 1 and 3**: a stranger could cut a host off from its own mediator where they
could not before.

The owner was asked "When should we stop sending to a server that keeps failing?" and chose option 1
(literally: "D1. Option 1."): pause only the address that failed. **This departs from the issue's "scheme +
authority" by owner decision.** What it costs: a dead server with many addresses gets up to five tries per
address, and the plan's argument against it (a stranger has unlimited addresses per server) is met by the
bound of 256 and by not storing over-long ones.

## What stays as it is (goes into the docs)

- Whoever uses exactly your endpoint address shares its breaker. Its state then follows from what that
  address answers, to you as to them.
- An address with a path and query longer than 2,048 characters has no breaker. Every send to it uses all
  its retries. It affects no other address, and a stranger gets the same number of tries by varying a
  short address.
- A peer that never answers does not open its breaker when sends go one after another: each default
  timeout takes 30 s, the length of the window, so five never fall into one window. Reproduced at a
  scale of 600 ms: three sends in a row all timed out; with six at once the breaker opened. This is so
  on `main`. The docs will say it; changing the window is not part of this issue.

## Steps

- [x] `src/DidComm.Transports.Http/HttpDestinationPipelines.cs` (new, internal): table, key, cap,
      status-only copy.
- [x] `HttpDidCommTransport.cs`: use it per hop; class docs say the breaker is per destination.
- [x] `HttpResiliencePipelineFactory.cs`: return `Build`; correct "N consecutive failures". The
      `ShouldHandle` predicates are not touched (#129).
- [x] `HttpTransportOptions.cs`, docs of two options:
  - `CircuitBreakerFailureThreshold`: per destination; opens when at least this many attempts, retries
    included, were made within `CircuitBreakerOpenDuration` and all failed; one success in that time
    keeps it closed; slow timeouts one after another do not add up; values below 2 count as 2.
  - `CircuitBreakerOpenDuration`: how long sends to that destination fail without an attempt, after
    which one attempt decides; also the window above. At most 256 destinations are remembered.
- [x] New tests, existing tests, docs, CHANGELOG (below).
- [x] The status-only copy disposes the original answer inside the attempt, also when the copy fails; many
      failed answers leave no connection open.
- [x] QA pass, adversarial pass (results below).
- [x] The key is the endpoint address: code, tests, docs, CHANGELOG.
- [x] Mutations on the changed key, a short adversarial look at it.
- [x] Local gate, PR.

### New tests: `tests/DidComm.InteropTests/Transports/HttpTransportBreakerPerDestinationTests.cs`

They assert attempts made and destinations reached, never the exception type of a failed send (#132).

| Test | Proves | Mutation that turns it red |
|---|---|---|
| A dead peer (refused, 503) does not block a healthy destination; real sockets, default breaker settings | the issue; **red on `main`** | one constant key |
| After the threshold, a send to the same address makes no attempt | there still is a breaker | a new pipeline per send |
| Spellings of one request share a breaker (list above) | the key | `Uri.Host`, the original string, or the whole address with user info or fragment as key |
| Another port, scheme, host, path or query, or a trailing dot, has its own | the key | drop port, scheme, path or query; ignore the path's letter case; strip the dot |
| Failures behind a 307 open the target's breaker, not the redirecting server's, and an open one stops a redirect to it | per-hop key | key from `request.Endpoint` |
| Through a `TrustedProxy`: one destination failing leaves another reachable; with the proxy down, a second destination is still tried | the key is the destination | key from the proxy's address |
| Many threads asking for the same new destinations all get the same pipeline | one breaker per destination | lookup outside the lock |
| At the cap the count stays at 256, the least recently used goes, a recently used one stays | the bound | no removal; oldest added first |
| A forgotten destination with an open breaker is tried again | forgetting never blocks | removal refuses new destinations |
| After a 503 the request and the original response can be collected while the breaker lives | the byte bound | return the response as received |
| The table does not keep an address as it was written (user info, fragment) | the byte bound | an entry that holds the `Uri` or its original string |
| An over-long host, an unmappable one and an over-long path and query: nothing stored, retries still made, same exception as today | such hosts | remove the catch; store them |
| Options Polly rejects fail in the constructor; a later change to the options has no effect | built once | `() => Create(_options)` |

### Existing tests that rely on one shared breaker

- [x] `DirectPushEndpointsQaTests.Control_the_hosts_own_breaker_opens_on_its_own_failures_in_this_configuration`
      asserts the defect (a send to another host is blocked). It asserts now that a second send to the
      failing address makes no POST and that the other host is reached.
- [x] Three tests would pass without proving anything, because their last send goes to another host:
      `DirectPushEndpointsQaTests.A_misbehaving_endpoint_…`, `DirectPushEgressTests.AD6_…` and
      `HttpTransportTrustedProxyTests.Refusals_do_not_count_toward_the_shared_circuit_breaker` (now
      `…_the_destinations_circuit_breaker`). Their
      last send goes to the address that failed. Each is checked with a mutation.

### Docs

- [x] PRD FR-TRN-08: the breaker is per endpoint address, bounded; acceptance row.
- [x] `docs/codebase-architecture.md`: a short passage on the table, key and bounds; "the shared
      breaker" in the known limits of the proxy section; the direct-push notes on why it has its own
      transport.
- [x] `DirectPushSender.cs` remarks: the host's breaker would now stop only that endpoint. The
      private transport stays: no retry, a breaker that never opens. Comments only.
- [x] Sample 04 (`InboxRelaySink.cs`, `README.md`; `Program.cs` if still untrue) and the two comments in
      cookbook section P.
- [x] CHANGELOG, first entry under `[Unreleased]`, and the "shared circuit breaker" wording in the
      unreleased `TrustedProxy` entry.

## Not in this change

- Which failures are retried or counted, including refusals by the outbound guard at connect time (the
  issue's second bullet) and by the proxy: #129.
- The exception a caller sees when a breaker is open: #132.
- The WebSocket transport: it has no circuit breaker.

## For the parallel changes

- #129: inside the pipeline, an answer of 400 or above carries its status and reason phrase only, no
  headers and no request. A predicate that needs more has to be settled with this change.
- #132: the wrap goes around the same `ExecuteAsync` statement in `SendAsync`.

## Who decided what

- **Owner decision** (2026-12-28, literally: "D1. Option 1."): the breaker belongs to the endpoint address
  that failed, not to its server.
- **Ours, approved by the owner with the plan** (2026-12-28, literally: "plan for #131 approved"): the cap
  of 256, least recently used, the trailing dot as its own destination, the status-only copy, and
  documenting the timeout limit instead of changing it.
- **Ours, made while changing the key**: no breaker above 2,048 characters of path and query.
- **The coordinator's call**: the issue's second bullet is handled in #129.

## Review

**QA pass (key: server).** No defect in the code. Three statements in the docs were wrong or unclear and
were corrected, among them which failures count. 13 test cases were kept. Sample 04 and the cookbook ran
offline.

**Adversarial pass (key: server).** It showed that a stranger can block a host's own mediator, see "The key
was changed". Two more statements in the docs were corrected. The lock, floods of destinations, removal
while a send is in flight, memory and key confusion held. 6 test cases were kept.

**Second adversarial look (key: address), only at the key.** No way found to open the breaker of an address
other than the one named.
- 60,000 random addresses per run through real sockets, directly and through a `TrustedProxy`: every key
  went with exactly one request line, `Host` header and server.
- Addresses over 2,048 characters are the safe direction, as assumed: nothing is stored, and a stranger
  gets the same number of tries by varying a short address. At 2,048 characters a full table takes about
  3.5 MB.
- Filling the table costs a stranger 256 requests and gains that a dead peer is tried again. No send was
  blocked.
- No test would have noticed if the table kept the address as written, whose user info and fragment have
  no length limit. That test was added.

**Mutations.** 29 on the changed key, table and direct-push path. Each turned at least one test red, and the
tests were green again after each was taken back.

**After #129 was merged into this branch.** Its predicate, its mark on a refusal and `HttpTransportRefusalTests`
are unchanged: #129 decides which failures count, this change which breaker counts them. Four conflicts, one
in code comments and three in docs, keep both texts. The docs of `CircuitBreakerFailureThreshold` now say
that a refused destination is not a failure. 15 mutations of the merged pipeline, three of them of #129's rule,
each turned tests red, and the tests were green again after each was taken back.

**Local gate, on the merged branch.** Release build with warnings as errors: 0 warnings. Full test
suite: 13,297 passed, 0 failed, 17 skipped (none of them in the new tests). `dotnet pack` with package
validation passed.
