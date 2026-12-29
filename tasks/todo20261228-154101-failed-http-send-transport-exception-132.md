# #132: a failed HTTP send reaches callers as TransportException

Status: **third external review answered; waiting for the next.** Owner decision on 2026-12-28, quoted literally: "plan for #132 approved, cover
every failed HTTP send". The scope is the owner's decision (option 1 at the end of this file). Everything
else here is ours, approved by the owner with the plan.
Branch `fix/open-breaker-transport-exception-132`, from `main` at `f2cb596`. Part of #88 (2.0.0).

## What is wrong

`IDidCommTransport.SendAsync` documents one exception for a send that fails: `TransportException`.
`DidCommClient`, `MediationClient` and `PickupClient` document the same. `HttpDidCommTransport.SendAsync`
(L159-165) awaits its Polly pipeline with nothing around it, so only a failure that comes with an HTTP
answer (a 503, a refused redirect) is a `TransportException`. Everything that fails without an answer
leaves as whatever Polly, `HttpClient` or a host's own handler threw.

A host whose polling loop catches `TransportException` therefore stops at the first open breaker.

## Reproduced on `f2cb596` (scratch programs, not committed)

A loop around `PickupClient.FetchAsync` that catches only `TransportException`, a mediator that answers
503, breaker threshold 2:

```
round 1: caught TransportException status=503
round 2: caught TransportException status=503
round 3: LOOP DIED with Polly.CircuitBreaker.BrokenCircuitException: The circuit is now open and is not allowing calls.
```

`GetStatusAsync`, `AckAsync`, `RequestMediationAsync`, `QueryRecipientsAsync`, `DidCommClient.SendAsync`
and `SendPackedAsync` throw the same type while the breaker is open. The same happens for a send whose own
retries open the breaker: it made two POSTs and still ended in `BrokenCircuitException`.

## What leaves the pipeline call, and what the caller will get

| What happened | Today | After |
|---|---|---|
| Breaker open (`BrokenCircuitException`; `IsolatedCircuitException` derives from it and can only come from a host's own breaker) | raw | `TransportException`, original inside |
| No answer within `RequestTimeout` (`TimeoutRejectedException`) | raw | `TransportException`, original inside |
| `HttpClient.Timeout` (`TaskCanceledException`), caller's token live | raw | `TransportException`, original inside |
| Refused, unresolved or dropped connection, TLS, proxy tunnel (`HttpRequestException`) | raw | `TransportException`, original inside |
| Outbound guard's refusal at connect (`TransportException` inside `HttpRequestException`) | `HttpRequestException` | **the guard's own `TransportException`**, same type and message, as through a `TrustedProxy` |
| A host's own handler throws anything else | raw | `TransportException`, original inside |
| Anything already a `TransportException` | as is | as is |
| `ObjectDisposedException` (the container is gone) | raw | raw, as the WebSocket transport does |
| The caller's token is cancelled | `OperationCanceledException`, except when a host handler reports it as another type | always `OperationCanceledException`; another type becomes its inner exception |
| Media type that does not parse (the caller's own argument) | `FormatException` | `FormatException`, checked before the send |
| 307 whose relative `Location` is not a usable URI (`//[bad`, `//host:99999/`) | `UriFormatException`, thrown after the pipeline | `TransportException` with status 307, as for an unusable absolute `Location` today |

The last row is a second gap in the same contract, found while reproducing. No open issue covers it.

Three rows are no longer true after the reviews: the outbound guard's refusal at connect, "Anything already a
`TransportException`" and `ObjectDisposedException`. See "After the first review" and "After the second review"
below.

## Design

1. In `HttpDidCommTransport.SendAsync`, a `try`/`catch` around the pipeline call only, with one private
   static method that maps the exception to what the caller gets, or `null` to let it through untouched.
   It sits outside the pipeline, so what is retried and counted (#129) and which breaker is used (#131)
   see the same exceptions as before.
2. Order of the rules: the caller's token first, by its state and not by the exception's type (L-077);
   then `TransportException` and `ObjectDisposedException` as they are; then the guard's refusal; then the
   wrap.
3. The guard's refusal is looked for **only inside an `HttpRequestException`**, and only one with no HTTP
   status. Polly puts the last failure inside `BrokenCircuitException`, and today that can be another
   destination's: searching there would hand a caller the refusal of a host it never sent to.
4. `HttpStatusCode` is always `null` on a wrapped failure, also when the inner `HttpRequestException` has a
   status: a host's authentication handler can put its own token server's 401 there, and direct push would
   read that as the recipient refusing the message. `Scheme` is that of the hop that failed. The guard's
   connect-time refusal keeps `Scheme` `null`, as it has today.
5. Messages are fixed text plus, for `HttpRequestException`, the name of its `HttpRequestError` value. No
   URI, host name, peer text or inner message (#133 covers the messages that exist). The open-breaker
   text does not say "not sent": the send may have made attempts before its breaker opened.
   - "The HTTP send failed: the circuit breaker is open after repeated failures. Try again later."
   - "The HTTP send failed: no answer arrived in time."
   - "The HTTP send failed (ConnectionError). The inner exception says why."
   - "The HTTP send failed. The inner exception says why."
6. One Debug line in the transport, "HttpDidCommTransport POST over {Scheme} failed: {ExceptionType}", with
   the original's type name, guarded like the accepted line. Without it the change would make every
   "Send failed with {ErrorType}" line and direct push's line say `TransportException`, and the logs would
   no longer tell an open breaker from a refused connection.
7. `Uri.TryCreate(currentUri, location, …)` for the 307 `Location`; a failure falls through to the existing
   non-2xx refusal.

No architect agent was used: the choices are the five above, and each was run in a throwaway copy.

### Tried in a throwaway copy (rules 1-5 and 7; the Debug line and the WebSocket change were not)

The loop above survived five rounds, and every row of the table gave the "After" column. The full suite
(Release) on that copy: Core 3208 passed, Mediator 6753 passed, Interop 3173 passed and 20 failed. All 20
are test rows that pin a raw exception type (11 test methods, listed under Tests). The two skipped contract
rows passed.

## The consumers

- **Direct push** (`DirectPushSender`, L330): `catch (TransportException) when HttpStatusCode is int` still
  means "the endpoint answered". A wrapped failure has no status, passes that filter by and ends as
  "not delivered", as the raw exception did. L310 is around the guard check before the send: unaffected.
  `PushDispatcher` decides by its deadline token: unaffected. No code change.
- **`MediatorClientChannel`** passes a send's failure on as it is and decides its own deadline by token
  state: unaffected.
- **`LiveDeliveryStream`** retries `TransportException` and ends on an unknown type. It requires a WebSocket
  route, so HTTP failures do not reach it.
- **Sample 04**: `InboxRelaySink` records `TransportException` in place of `HttpRequestException`; no code
  change. `Program.cs` L337 catches both shapes of the guard's refusal and becomes
  `catch (TransportException ex)`.
- **Cookbook P** catches a refusal from the guard itself: unaffected.
- **Facade logs and traces**: "Send failed with ..." and the span's error type become `TransportException`
  for these failures, as they are for WebSocket sends. An `HttpClient.Timeout` was not logged as a failed
  send at all (it looked like a cancellation) and now is.

## The WebSocket transport

Checked with the same matrix: a refused connection, an unresolved name, both guard refusals and faults of a
host's `Connect` delegate all arrive as `TransportException`. It has no breaker. **It does not have this
defect.**

One related case: when the caller cancels and the connect step reports that as a `WebSocketException`, the
last attempt ends in "failed after exhausting the reconnect budget" instead of a cancellation (FR-API-07:
cancellation is decided by the caller's token). Reproduced with a host `Connect` delegate; not seen with a
real `ClientWebSocket`, which was not tried. Planned here as one `catch` clause and one test, because a
found defect without an issue is fixed in the PR. It stands alone and can be struck.

## Files

- [x] `src/DidComm.Transports.Http/HttpDidCommTransport.cs`: the design above; `<exception>` docs on
      `SendAsync`; one sentence in the class remarks.
- [x] `src/DidComm.Transports.WebSocket/WebSocketDidCommTransport.cs`: the cancellation clause.
- [x] `src/DidComm.Core`, XML docs only: `IDidCommTransport.SendAsync` and `ITransportRouter.SendAsync` name
      connection failures, timeouts and an open breaker, and say cancellation is the caller's;
      `TransportException`'s list of failure paths.
- [x] `src/DidComm.Mediator/Pipeline/IDirectPushSender.cs`: the exception doc (a transport failure without a
      status).
- [x] `samples/04-MediatorAgent/Program.cs`: the simpler catch and its comment.
- [x] Not `HttpResiliencePipelineFactory.cs`, and not the breaker options' docs (#129, #131).

## Tests

New, in `tests/DidComm.InteropTests/Transports/HttpTransportSendFailureTests.cs` unless named. Each is run
against the mutation beside it, and the code is rebuilt after the mutation is reverted (L-071).

| Test | Proves | Turns red when |
|---|---|---|
| Open breaker, from an earlier send and from the send's own retries | `TransportException`, inner `BrokenCircuitException`, status null, scheme set | the wrap is removed |
| `RequestTimeout`; `HttpClient.Timeout` | the same for both timeouts | `OperationCanceledException` is let through by type |
| Host handler faults: `IOException`, `InvalidOperationException`, cancellation with the caller's token live, `IsolatedCircuitException` | nothing raw escapes | the wrap is narrowed to Polly and HTTP types |
| Host handler's `TransportException`, `ObjectDisposedException` | pass as the same object | either is wrapped |
| Inner `HttpRequestException` carrying a 401 | `HttpStatusCode` stays null | the status is copied |
| Broken circuit whose last failure was another host's guard refusal | the caller gets the breaker's text, not that refusal | the refusal is looked for in any chain |
| Guard refusal at connect | the guard's own exception, message intact, once in the chain | it is wrapped |
| Caller cancels: clean, and with the handler reporting `IOException`, `BrokenCircuitException`, `TransportException` | `OperationCanceledException` every time | the decision goes by type |
| Messages of every wrapped kind | contain no host, path or inner text | an inner message or the URI is added |
| Media type that does not parse | `FormatException`, no request made | the early check is removed |
| 307 with each unusable `Location` | `TransportException`, status 307, one POST | `new Uri(base, location)` comes back |
| The Debug line | scheme and original type only; a throwing logger changes nothing | the line logs the outer type, or loses its guard |
| `Mediator/Client/PickupClientOpenBreakerTests.cs`: a loop that catches only `TransportException`, against the test mediator | the loop sees the open breaker, the mediator recovers, the loop fetches the waiting message | the wrap is removed |
| WebSocket: the caller cancels and `Connect` reports a `WebSocketException` | `OperationCanceledException` | the clause is removed |

The end-to-end test uses one destination and 503 answers, so it holds whichever of #129 and #131 lands
first. It waits for the event it asserts: the mediator recovers only after the loop has seen the breaker
open. The breaker's shortest open time is 500 ms of real time (Polly's floor).

Changed, because they pin the raw type:

- [x] `HttpTransportConnectFailureContractTests`: both rows un-skipped, the "known gap" text removed.
- [x] `HttpTransportPolicyInheritanceTests` (3 methods), `HttpTransportTrustedProxyTests` (2),
      `HttpTransportDirectHintTests` (2), `ProxiedLiteralProbes` (1), `DirectPushEgressTests.cs` (2),
      `DirectPushEndpointsQaTests` (1): expect `TransportException` and check the raw type, its
      `HttpRequestError` and the proxy hint on the inner exception, so no assertion is lost.
- [x] `InboxRelaySinkTests`: the refused connection is pinned as `TransportException`; its "today" comment goes.
- [x] `ClassificationAndLeakProbes`' skipped test stays skipped: it is about retries (#129).

## Docs

- [x] PRD FR-TRN-08: a send that fails without an HTTP answer is a `TransportException` with no status and
      the original inside; the tests that show it.
- [x] `docs/codebase-architecture.md`: step 7 of the send flow; the direct-push sentence at L2748. The
      "Known limits" bullet at L616 is about retries and counting and stays with #129.
- [x] CHANGELOG, first under `[Unreleased]`:

  > ### Changed: a failed HTTP send is always a `TransportException` (#132)
  >
  > **Check your `catch` clauses.** A send over HTTP that failed without an answer used to throw whatever was
  > underneath: Polly's `BrokenCircuitException` or `TimeoutRejectedException`, `HttpRequestException`, or
  > `TaskCanceledException` for `HttpClient.Timeout`. It now throws the documented `TransportException`, with
  > that exception as `InnerException` and no `HttpStatusCode`. Code that catches one of those types around a
  > send still compiles but no longer matches: catch `TransportException` and look at `InnerException`. Your
  > own cancellation is still an `OperationCanceledException`.

  followed by one line each for the guard's refusal, the 307 `Location`, the log and trace type and the
  WebSocket cancellation. The older unreleased entry that records this gap as "not changed" (#97) gets a
  pointer to this one.
- [ ] No lesson unless a review finds something.

## Public API

No member is added, removed or changed; package validation against 1.5.1 has to stay green. The exception
type is a visible behaviour change for users of the published `DidComm.Transports.Http`.

## Not in this PR

- Which failures are retried or counted (#129), and how the breaker is keyed (#131).
- The endpoint URI and reason phrase in the existing messages (#133).

## Steps after approval

- [x] Red first: the new tests fail on the branch base.
- [x] Implement, then the mutation runs in the table.
- [x] One QA pass, one adversarial pass, fixes.
- [x] Local gate (build, test, pack), push, PR, CI.

## The scope: decided by the owner

How much this PR covers was put to the owner as two options: every HTTP send that fails without an answer
(recommended), or the open breaker only. **Owner decision: the first** ("cover every failed HTTP send").

## The coordinator's calls (the owner saw them before approving)

- The unusable 307 `Location` is fixed here, in public.
- The WebSocket cancellation clause is built, after trying it with a real `ClientWebSocket` as well as with
  a host's `Connect` delegate. The docs and the CHANGELOG say only what was reproduced.

## What changed while building

Ours, inside the approved scope:

- **The `try` starts earlier than planned.** The plan wrapped the pipeline call only. QA showed two things
  that fail before it: the host's handler factory (`IHttpClientFactory` runs it again every two minutes, so
  it can fail in a running host) left raw, and a cancelled send through a `TrustedProxy` to a refused
  destination was the guard's refusal. `CreateClient` and the destination check are now inside the same `try`.
- **A cancelled read of a returned body** could come back as accepted with its response discarded, when the
  stream reported the cancellation as another type. One clause, decided by the token.
- **Two log lines this change would have made worse.** A receiving host whose own handler fails to send logs
  the Error "inbound processing failed", not the Warning about the peer's envelope (`TransportException` is
  a `DidCommException`, and `HttpRequestException` was not). The direct push's "the send failed with ..."
  line also names the innermost type.
- **The guard's refusal keeps its stack trace** (`ExceptionDispatchInfo`), and the WebSocket clause puts the
  classified `TransportException` inside the cancellation, never its private `FatalSendException`.
- **The guard's refusal is taken only when it is the direct inner exception.** The adversarial pass showed
  that a host's own breaker reporting as `HttpRequestException` could still hand out the refusal of another
  host from deeper in the chain.
- **Two warnings for hosts that retry**, in the CHANGELOG and one in the `SendAsync` docs too: an open breaker
  fails at once, so a loop needs a delay; and a failure without a status may still have been delivered.
- **`tools/interop-live`**: three expectations of the mediator leg matched an outer `HttpRequestException`;
  they now match the `TransportException` with the original inside.
- **The WebSocket cancellation was seen with a real `ClientWebSocket` too**, when the peer fails the
  connection within about a millisecond of the caller's cancellation. A cancellation alone was always an
  `OperationCanceledException`. The CHANGELOG names both cases.

## Results

Local gate on the final code (`16315cc`), Release: build with warnings as errors, 0 warnings; Core 3208 passed
and 5 skipped, Mediator 6754 and 9, Interop 3253 and 3, none failed; pack with package validation against
1.5.1 passed.

- **QA** compared retries and breaker counting with `f2cb596` over 56 sequences of sends: the same POSTs and
  outcomes. It found the three gaps outside the first `try` and the two log lines listed above. All fixed,
  each with a test that failed before.
- **The adversarial pass** sent 158 kinds of malformed answer over real sockets, in four shapes of send: only
  `TransportException` came out. It found the refusal taken from too deep in the chain (fixed, test failed
  before), the two warnings for hosts that retry (written), and three behaviours no test pinned (tests added).
- **Left as it is:** other log lines that name the type of a failed send now say `TransportException`; the
  transport's Debug line has the original type, and the CHANGELOG says so.

## After the first review (2026-12-28, on `5296e7a`)

All four findings were reproduced on the reviewed commit before anything was changed, and all four are
valid. The changes to the approved plan here are ours, made because of the review; the owner did not decide
them.

**The rule now.** An exception that comes out of the pipeline call was made by host code or by a library
under us, unless our own guard marked it. A type proves nothing, because a host can throw any of them. So
the design's rules 2 and 3 are replaced:

| Told apart | By |
|---|---|
| The caller's cancellation | the state of the caller's token, first |
| The disposed container | asking the container whether it is disposed |
| The guard's refusal at connect time | the guard's own mark (`RefusedAtConnect`), set where it refuses; the same two hunks as in PR #152 |
| Everything else, a `TransportException` with or without a status included | wrapped: fixed text, no status, the original inside |

The guard's check before the pipeline (with a `TrustedProxy`) is our own code. Its call is outside the
mapped `try` again, so its refusal needs no rule there.

- [x] **Finding 1** (a regression of this PR): a `TransportException` that a host's own connect callback
      threw came out as if the guard had refused. Only a marked one is handed on now.
- [x] **Finding 2**: one passing `ObjectDisposedException` under one send ended a polling loop. It leaves as
      it is only when the container is disposed. A transport built by hand has no container to ask; there it
      is a failed send, the side on which a loop goes on.
- [x] **Finding 3**: a 401 that a host's handler threw kept its status, and the direct push read it as the
      recipient's refusal. Wrapped without a status.
- [x] **Finding 4**: a cancelled read that ended early was "accepted, response discarded". Every discard goes
      through one method, which asks the token first. The sweep found one more exit: without a declared
      length, a stream that reports the cancellation as its end gave back a cut-off body as if it were whole.

**What a disposed container really does** (run, not assumed): `IHttpClientFactory` hands out a handler that
is already built without asking the container, so sends go on working after disposal until the handler's
lifetime ends (two minutes by default). Then, or when none was built, the send ends in an
`ObjectDisposedException`. The CHANGELOG and the docs said "a send after disposal is an
`ObjectDisposedException`"; they are corrected.

**The same two rules elsewhere:**

- *WebSocket transport*: it had finding 2 as well (an `ObjectDisposedException` from a host's `Connect`
  delegate, with the transport alive). Fixed by its own disposed flag. A host's `TransportException` with a
  status was already wrapped without one.
- *Direct push*: it decides on `HttpStatusCode` only, so the fix in the transport is enough. Its private
  transport is built by hand; a disposed object under a push is a push that did not deliver.
- *`DidCommClient`, return route*: a cancelled unpack that a resolver reports as its own failure was a
  `TransportException` with status 200. Now a cancellation, decided by the token.

**Tests that changed, because they pinned the wrong behaviour:** the row that let a handler's
`TransportException` and `ObjectDisposedException` through is gone, and both types are now rows of the test
that expects a wrap; the WebSocket test that threw an `ObjectDisposedException` from a live transport and
expected it raw now disposes the transport for real and has the live twin. The new tests dispose a real
container. Lesson L-102.

## Added to this PR: the .NET 10 address parser that throws

**Owner decision (2026-12-28), quoted literally: "approved, work around the .NET bug in PR #153".** How it is
built is ours.

`Uri.TryCreate` on .NET 10 throws an `IndexOutOfRangeException` for a few texts, the simplest being
`file://` and one bidirectional control character (dotnet/runtime#1487 and #137401; fixed in .NET 11 by
dotnet/runtime#121653). A peer can write that text in a DID document, a message or a `Location` header.

- [x] One internal helper in Core, `UntrustedUri`, catches that one type and answers `false`. It says when it
      can go.
- [x] Used where somebody else's text is read: `DidCommClient.SendAsync`, `ResolveDirectEndpointAsync` (the
      mediator client), `OutOfBand.ReadWebRedirect`, `TraceObserver.ShouldReport`, `RoutingDidValidator`,
      and the `Location` of a 307. For the last, the throw comes from reading `response.Headers.Location`
      itself, seen over a real socket. Each place does what it did before for an address it cannot use.
- [x] Not used for the allow-list of `TraceOptions` (the host's own setting) and the WebSocket transport's own
      pool key.
- [x] Checked and in order: NetDid resolves such a document without throwing; a WebSocket handshake that is
      redirected to such an address was a `TransportException` already.
- [x] Each place has a test with real input, red when that place alone goes back to `Uri.TryCreate`.
- [x] On .NET 11.0.1 (the runtime only, the same test assemblies) the tests of this change and all HTTP and
      WebSocket transport tests pass. There the parser does not say "no" either: it takes the text for a
      `file:` address. No transport sends to one, so the outcome is the same. My first tests
      expected `false` on both and were corrected.
- [x] The released packages 1.0.0 to 1.5.1 were run on .NET 10.0.16: all throw, for all four calls named in
      the CHANGELOG.
- **Left as it is:** when a host logs the `"didcomm"` HTTP client at Trace level, .NET's own logging handler
  reads every response header, so there the throw comes from inside the pipeline, whatever the status, and
  the send is a `TransportException` without a status. .NET 11 does not do that.

## Results after the first review

Local gate on `a1cbf69`, Release: build with warnings as errors, 0 warnings; Core 3238 passed and 5 skipped,
Mediator 6755 and 9, Interop 3278 and 3, none failed; pack with package validation against 1.5.1 passed.

- Each rule of the mapping was broken once on its own (the container always or never seen as disposed, the
  mark not recognised, no token check at each exit of the body read or for the unpack), and each made at least one
  test fail.
- Trial merge with PR #152 at `97ccab9`: `src` and `tests` merge without a conflict and build without
  warnings, and the transport, direct-push and return-route client tests of both pass. Conflicts only in
  `CHANGELOG.md`, the PRD and `tasks/lessons.md`.

## After #129 landed on `main`

`main` (`216aef2`, PR #152) is merged in. The guard's mark is `main`'s, so this PR's diff no longer has it; both
CHANGELOG entries, both parts of FR-TRN-08 and both lessons are kept.

- #129's tests pass unchanged on the merged code. A refusal by the proxy is a `TransportException` without a
  status and with .NET's exception, which has the proxy's status, inside.
- Broken once each on the merged code: the mapping takes any inner `TransportException` for the refusal; it wraps
  the marked one too; it copies an inner status; the guard leaves out the mark, for a private address and for a
  name the lookup cannot take; the retry ignores the mark. Each made at least one test fail.

## After the second review (2026-12-28, on `0afef25`)

The four fixes of the first round were confirmed. Four new findings, each reproduced by a test that failed on
the reviewed code before anything was changed. Two are regressions of this PR, two were on `main` before.

- [x] **Finding 1** (a regression): the guard's refusal of *another* request (a handler's token request through the
      same client) was handed to the caller as this send's own, and handing one object on for every send made
      its stack trace grow. It is the second break of "which exceptions pass through as they are".
      **The coordinator's call: remove the passing through**, instead of a third way to recognise our own
      exception. Whatever comes out of the client factory and the pipeline is now inside a new exception of ours.
      This changes a row of the plan the owner approved: a refusal at connect time is inside the
      `TransportException`, below .NET's `HttpRequestException`, and no longer the exception itself. Nothing needed the
      direct form: the direct push and the clients read the type and the status, both unchanged; sample 04
      prints the innermost message; and the scheme, which the refusal did not have, is now set.
      Ours: with the container disposed, the caller still gets an `ObjectDisposedException`, a new one with the
      original inside. A loop that catches `TransportException` would otherwise never end there.
- [x] **Finding 2** (a regression): a logging provider that throws at the facade's "Send failed" line replaced the
      failure. `DidCommClient` now logs through one wrapper that swallows it (`QuietLogger`), so its other
      lines are covered too: a failed pack, a failed unpack and a dropped returned message each had the same
      defect. The existing helpers (`SafeLog`, `MediatorLog`) are in packages Core cannot reference. The other
      lines on these paths (both transports, the mediator's push, the clients, the receiving host) were guarded
      already.
- [x] **Finding 3** (on `main` too): what the response's content throws while it is disposed replaced the answer.
      `ResponseCleanup.DisposeQuietly` never throws; #131 uses the same file. The sweep found the same for the
      stream of a returned body: one that was read in full was discarded when closing it failed.
- [x] **Finding 4** (on `main` too): the length of a returned body is now asked inside the guarded read.

**Tests that changed:** six that looked for exactly one `TransportException` in the chain of a refusal, or for any
one, now look at the innermost exception. The test that pinned the direct form now pins the wrapped one, for the
endpoint and for the target of a 307.

**Left as it is:** .NET's own log lines of the `"didcomm"` client are written inside the pipeline. A provider that throws
there ends the send as a failure, with a `202` already received. That is `HttpClient`'s doing; a host can take those
loggers off with `RemoveAllLoggers()`.

**Checks.**

- [x] The new tests on the code that was reviewed: every finding red. On the fix: green.
- [x] Broken once each on the fixed code: a plain `Dispose()` of the response, an unguarded close of a returned body's
      stream, the disposed container wrapped like the rest. Each made at least two tests fail.
- [x] Local gate on `1ca44bb`: Release build with warnings as errors, Core 3245 passed / 5 skipped, Mediator 6755 / 9,
      Interop 3373 / 2, 0 failed, and `dotnet pack` with package validation against 1.5.1.

## `main` with #131 (PR #155), and the third review (2026-12-28, on `0cd5e54`)

**The merge.** In `SendAsync`, the pipeline of the hop's address (`_pipelines.For`) and `StatusOnly` are now inside the
`try` that maps what is thrown. Both sides' texts are kept, and #132's now say that a breaker is the breaker of one
address. In the two tests that both changes edited, both checks are kept.

- [x] Joint test: while the breaker of one address is open, a send to it, direct or over a 307, is a `TransportException`
      with the `BrokenCircuitException` inside, and another address of the same host is still sent to.
- [x] Broken once each on the merged code: one breaker for all addresses, no `StatusOnly`, `StatusOnly` with a plain
      `Dispose()`, no mapping, and a refusal through the proxy that is counted. Each made at least one test fail; the
      joint test and the two shared tests each fail under the change they are there for.

**The review.** The two regressions of the round before are confirmed fixed. Two points:

- [x] **The factory test read the process's proxy** (a mistake in our test): its own `HttpClient` now has `UseProxy = false`.
      Every test class this PR adds or changes was then run with the reviewer's `HTTPS_PROXY` and `NO_PROXY`, and again
      with `HTTP_PROXY`, `HTTPS_PROXY` and `ALL_PROXY` set and nothing on this machine exempt: all pass.
- [x] **A returned body could complete after `RequestTimeout`** (on `main` too, FR-RR-07). After every read, in both
      paths, the caller's token and then the budget are asked before the count is used. The new tests
      (`HttpTransportReadDeadlineTests`) were red in all nine cases of a passed deadline. Two more were red that the
      review did not name: with a declared length, a caller's cancellation during the last read was ignored.
      Broken once each: either path without the check, no budget check, no caller check.
- [x] Local gate on `f30d9a4`: Release build with warnings as errors, Core 3245 passed / 5 skipped, Mediator 6755 / 9,
      Interop 3472 / 2, 0 failed, and `dotnet pack` with package validation against 1.5.1.
