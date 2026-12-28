# One circuit breaker per destination in the HTTP transport (#131, epic #88)

Status: **approved by the owner on 2026-12-28** ("plan for #131 approved"); being built.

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
2. **The key is scheme, host and port, as `HttpClient` connects** (`Uri.Scheme`, `Uri.IdnHost`,
   `Uri.Port`). Spellings that make the same request share a breaker; any other spelling gets its own.
   - Same breaker: letter case, `:443` on https, user info, path and query, `bücher.example` and
     `xn--bcher-kva.example`, `2130706433` and `127.0.0.1`, long and short IPv6.
   - Own breaker: another port, http against https, and **a trailing dot**. `HttpClient` sends
     `Host: example.com.` for the dotted form, on another connection. If the two were merged, a
     stranger could publish the dotted form of somebody else's server, and wherever that server fails
     on such a `Host` the failures would block the real name. A separate breaker costs one entry.
   - A name and its address, or two names of one server, are different destinations.
   - A host no server can have (longer than 255 characters, or one `IdnHost` cannot map) gets a
     pipeline that is not stored: retry and timeout work, nothing is remembered, and the send fails
     with the error it fails with today.
3. **Bounded in count: 256 destinations, least recently used forgotten first.** Lookup, build and
   removal happen under one lock, so two first sends to one destination get the same breaker. A send in
   flight finishes on the pipeline it holds, even if its entry was removed meanwhile.
   - Being forgotten closes a breaker early. It never blocks a send. Whoever makes this host send to 256
     other destinations gains that a dead peer is tried up to 5 more times.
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
5. **Redirects.** A followed 307 uses the breaker of the server it points to.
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

## What stays as it is (goes into the docs)

- Everyone behind one scheme, host and port shares a breaker, whatever the path. So a stranger who names
  your mediator's server as their endpoint, or redirects to it, can open its breaker for you if that
  server answers 5xx or 408 there, or does not answer, and nothing else you send to it succeeds in that
  time. Today any failing server of theirs does that to every destination. A key with the path would
  give a stranger unlimited keys per server, and the issue asks for scheme and authority.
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
- [ ] QA pass, adversarial pass, local gate, PR.

### New tests: `tests/DidComm.InteropTests/Transports/HttpTransportBreakerPerDestinationTests.cs`

They assert attempts made and destinations reached, never the exception type of a failed send (#132).

| Test | Proves | Mutation that turns it red |
|---|---|---|
| A dead peer (refused, 503) does not block a healthy destination; real sockets, default breaker settings | the issue; **red on `main`** | one constant key |
| After the threshold, a send to the same destination makes no attempt | there still is a breaker | a new pipeline per send; path in the key |
| Spellings of one request share a breaker (list above) | the key | `Uri.Host` or the original string as key |
| Another port, scheme, host or a trailing dot has its own | the key | drop port or scheme; strip the dot |
| Failures behind a 307 open the target's breaker, not the redirecting server's, and an open one stops a redirect to it | per-hop key | key from `request.Endpoint` |
| Through a `TrustedProxy`: one destination failing leaves another reachable; with the proxy down, a second destination is still tried | the key is the destination | key from the proxy's address |
| Many threads asking for the same new destinations all get the same pipeline | one breaker per destination | lookup outside the lock |
| At the cap the count stays at 256, the least recently used goes, a recently used one stays | the bound | no removal; oldest added first |
| A forgotten destination with an open breaker is tried again | forgetting never blocks | removal refuses new destinations |
| After a 503 the request and the original response can be collected while the breaker lives | the byte bound | return the response as received |
| An over-long and an unmappable host: nothing stored, retries still made, same exception as today | such hosts | remove the catch; store them |
| Options Polly rejects fail in the constructor; a later change to the options has no effect | built once | `() => Create(_options)` |

### Existing tests that rely on one shared breaker

- [x] `DirectPushEndpointsQaTests.Control_the_hosts_own_breaker_opens_on_its_own_failures_in_this_configuration`
      asserts the defect (a send to another host is blocked). It will assert that a second send to the
      failing site makes no POST and that the other host is reached.
- [x] Three tests would pass without proving anything, because their last send goes to another host:
      `DirectPushEndpointsQaTests.A_misbehaving_endpoint_…`, `DirectPushEgressTests.AD6_…` and
      `HttpTransportTrustedProxyTests.Refusals_do_not_count_toward_the_shared_circuit_breaker` (now
      `…_the_destinations_circuit_breaker`). Their
      last send will go to the destination that failed. Each is checked with a mutation.

### Docs

- [x] PRD FR-TRN-08: the breaker is per destination (scheme, host, port), bounded; acceptance row.
- [x] `docs/codebase-architecture.md`: a short passage on the table, key and bounds; "the shared
      breaker" in the known limits of the proxy section; the direct-push notes on why it has its own
      transport.
- [x] `DirectPushSender.cs` remarks: the host's breaker would now stop only that endpoint's server. The
      private transport stays: no retry, a breaker that never opens. Comments only.
- [x] Sample 04 (`InboxRelaySink.cs`, `README.md`; `Program.cs` if still untrue) and the two comments in
      cookbook section P.
- [x] CHANGELOG, first entry under `[Unreleased]`, and the "shared circuit breaker" wording in the
      unreleased `TrustedProxy` entry. Draft:

  > ### Fixed — one failing peer no longer blocks HTTP sends to every other destination (#131)
  >
  > The HTTP transport had one circuit breaker for all destinations: two failed sends to one peer could
  > make every send fail for 30 seconds, also to your own mediator. Each destination (scheme, host and
  > port) now has its own.
  >
  > - No code change is needed, and no option changed.
  > - A failing peer's breaker now opens on busy hosts too: a success elsewhere no longer keeps it closed.
  > - When your network or your `TrustedProxy` is down, sends to each destination use up their retries
  >   until that destination's own breaker opens.
  > - The transport remembers 256 destinations. The least recently used is forgotten first, and its
  >   breaker starts closed again.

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

The issue asks for a breaker per scheme and authority with a bounded cache. Everything else is **ours,
approved by the owner with the plan** (2026-12-28, literally: "plan for #131 approved"): the cap of 256,
least recently used, the trailing dot as its own destination, the status-only copy, and documenting the
two limits instead of changing them. Moving the issue's second bullet to #129 is the coordinator's call.
