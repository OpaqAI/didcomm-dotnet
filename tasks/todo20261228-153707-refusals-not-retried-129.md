# A refused destination is tried once and does not trip the circuit breaker (#129)

Branch: `fix/proxy-refusal-not-retried-129`, from `main` at `f2cb596`. Part of #88. Severity Low.
Status: **plan approved by the owner on 2026-12-28** ("plan for #129 approved"). Built;
in review (two reviews answered, see "Review of the pull request").

## Cause

The HTTP transport retries a failed send and counts it toward its circuit breaker through two
`ShouldHandle` predicates in `HttpResiliencePipelineFactory`. Both take every `HttpRequestException`.
Two failures arrive as that type although another attempt gives the same answer:

1. **The proxy refuses the destination.** `TrustedProxy` answers the `CONNECT` with `403`. .NET throws
   `HttpRequestException` with `HttpRequestError.ProxyTunnelError` and the proxy's status in `StatusCode`.
2. **Our own outbound check refuses the destination when the connection opens.**
   `OutboundEndpointGuard.ConnectAsync` throws `TransportException` inside the handler's connect callback,
   and .NET wraps it in an `HttpRequestException`. This happens on direct connections and for a
   destination the proxy bypasses. It is the second bullet of #131, handled here because it is the same
   predicate.

The WebSocket transport has half of the same defect. It has no breaker, and it already stops at our own
check's refusal (#72), but it spends its whole reconnect budget on a proxy's `403`.

## Reproduction (unchanged code, .NET 10.0.16, default settings: 3 retries, threshold 5, 5 reconnects)

| Case | Attempts, 1st send | Later send to a healthy destination |
|---|---|---|
| HTTP, proxy answers `CONNECT` with `403` | 4 | fails, 0 attempts, `BrokenCircuitException` |
| HTTP, proxy answers `407` | 4 | fails, 0 attempts, `BrokenCircuitException` |
| HTTP direct, private address refused at connect | 4 | fails, 0 attempts, `BrokenCircuitException` |
| HTTP, bypassed private destination refused at connect | 4 | fails, 0 attempts, `BrokenCircuitException` |
| HTTP direct, `307` to a private address | 1 + 4 | accepted (the `307` itself counts as a good answer) |
| HTTP direct, 312-character host name | 4 | fails, 0 attempts, `BrokenCircuitException` |
| WebSocket, proxy answers `403` | 6 | not applicable (no breaker) |
| WebSocket direct, private address refused at connect | 1 | already right (#72) |
| WebSocket direct, 312-character host name | 6 | not applicable (no breaker) |

Two sends to the refused destination were made before the "later send".

## What .NET 10 reports for each kind of proxy (measured against a local stand-in)

| Proxy | Destination | Proxy's answer | What the transport sees |
|---|---|---|---|
| `http`, `https` | https, ws, wss (`CONNECT`) | any status except `200` | `HttpRequestException`, `ProxyTunnelError`, `StatusCode` = that status (same on 10.0.0 and 10.0.16) |
| `http`, `https` | http (forwarded) | any status | an ordinary response with that status |
| `socks5` | any | reply 1 to 8, or an authentication failure | `ProxyTunnelError`, `StatusCode` null, inner type internal to .NET; the reply code is only in the message text |
| `socks4`, `socks4a` | any | reply 91, 92, 93 | the same as `socks5` |
| any | any | proxy can't be reached | `ConnectionError`, inner `SocketException` |
| `http` | https | closes without an answer | `ResponseEnded`, no status |

- **Forwarded http needs no change.** The proxy's `403` can't be told from the destination's own, and a
  `4xx` response is already neither retried nor counted.

## Design

1. **One rule for a proxy's answer: judge it as a destination's answer is judged today.** `5xx` and `408`
   are transient: retried and counted. Every other status is final. So `403` and `407` are final, and
   `502`, `503` and `504` are not.
   - `407` is final for two reasons. If the proxy asked for credentials .NET can offer, .NET has already
     offered them when the `407` surfaces, so another attempt sends the same ones. And some egress proxies use it
     to deny a destination: Stripe's Smokescreen answers a denied host with `407`, and `502` or `504` when
     it can't reach it (`pkg/smokescreen/smokescreen.go`, `rejectResponse`).
2. **Where it lives.** `TrustedProxyRoute.IsRefusal(HttpRequestException)`, in both copies of that class
   (HTTP and WebSocket), kept equal by `TrustedProxyRouteDriftTests`.
3. **Our own check's refusal is recognised by a mark.** `OutboundEndpointGuard.ConnectAsync` sets the
   internal `TransportException.RefusedAtConnect` on its two refusals, and the predicate looks for it on the
   `InnerException` of the `HttpRequestException`. No message text is read. (The approved plan went by the
   type alone, because "nothing else in the connect path throws that type". That is wrong: a host's own
   connect callback can. Changed in review.)
4. **HTTP: one predicate for both strategies.** `HttpResiliencePipelineFactory.IsTransient(Outcome<…>)`
   says what is transient. The breaker uses it as it is. Retry adds `TaskCanceledException`, which it
   handles today and the breaker does not (unchanged).
5. **WebSocket.** `ConnectPinnedAsync`, which already turns our own refusal into a final failure, does
   the same for `TrustedProxyRoute.IsRefusal`. The caller still gets a `TransportException`.
6. **A host name the lookup can't take (over 255 characters).** `OutboundEndpointGuard.ConnectAsync`
   refuses it with `TransportException`, as `Validate` already does since #110, instead of letting
   `ArgumentOutOfRangeException` out. Both transports then see an ordinary refusal.
   - A name that does not resolve and a refused connection stay `SocketException`: retried, as before.

The WebSocket message for our own refusal becomes neutral ("the outbound endpoint check refused the
destination"), because it can now also be a name that can't be looked up.

A prototype of this design, in a throwaway copy of the repository, gave 1 attempt in every refused row
above (2 for the `307`: the redirect, then the refused hop) and the later send was accepted. `502`, a name
that does not resolve and a refused connection kept 4 attempts and still opened the breaker. The transport,
direct-push and guard tests passed there except one, listed under Tests.

## Known limits (to document)

- **SOCKS.** A SOCKS proxy's refusal stays retried and counted. .NET gives the reply code only as message
  text, and SOCKS4 has one code for "rejected or failed". How far a counted failure reaches is the
  breaker's scope, which is #131.
- **A proxy that refuses with a `5xx`, or by closing the connection,** is retried and counted: that is
  what an outage looks like.
- **To Polly, a failure that is not counted is a good answer.** A refusal inside the window keeps the
  breaker closed, and a refusal as the probe after the cooldown closes it. A destination's `403` does the
  same today (measured side by side).

## Files

- [x] `src/DidComm.Transports.Http/HttpResiliencePipelineFactory.cs`: the shared predicate, class docs.
- [x] `src/DidComm.Transports.Http/TrustedProxyRoute.cs` and
      `src/DidComm.Transports.WebSocket/TrustedProxyRoute.cs`: `IsRefusal`.
- [x] `src/DidComm.Transports.WebSocket/WebSocketDidCommTransport.cs`: `ConnectPinnedAsync` and the comments
      on `FatalSendException` and the retry predicate.
- [x] `src/DidComm.Core/Transports/OutboundEndpointGuard.cs`: `ConnectAsync`, its docs.
- [x] XML docs only: `HttpTransportOptions` (`MaxRetryAttempts`, `TrustedProxy`) and
      `WebSocketTransportOptions` (`TrustedProxy`).

`HttpDidCommTransport.cs` does not change. The `CircuitBreaker*` option docs belong to #131.

## Tests

New HTTP tests go in a new file, `Transports/HttpTransportRefusalTests.cs`. They count attempts and check
that a later send goes out. They don't pin the exception type (#132) or a shared breaker (#131): where a
breaker has to be open, the blocked send goes to the same destination.

The first twelve rows are in `HttpTransportRefusalTests`. Settings: three retries and a breaker
threshold of four, so one transient failure makes four attempts and opens the breaker, and the next send to
the same destination makes none. "Before" is the unchanged source. Each mutation was built, tested,
reverted and rebuilt; the suite was green after the last revert.

| Test | Proves | Before | Mutation that turns it red (run) |
|---|---|---|---|
| [x] `A_tunnel_the_proxy_refuses_is_tried_once_and_not_counted` (`403`, `407`; `403` through an `https` proxy) | one `CONNECT` for each of five sends; another destination is reached | fails | the predicate ignores the proxy's refusal; only the breaker counts it; only the retry repeats it |
| [x] `A_tunnel_the_proxy_could_not_open_is_retried_and_counted` (`408`, `502`, `503`, `504`) | four attempts, then the breaker is open | passes | every tunnel answer is a refusal; the breaker counts nothing |
| [x] `The_proxys_answer_to_a_CONNECT_is_judged_like_an_answer_to_the_request_itself` (14 statuses) | same number of attempts for the same status | fails (9) | either rule changed alone |
| [x] `A_socks_proxys_refusal_is_retried_and_counted_the_documented_limit` | the documented limit | passes | a tunnel error without a status is a refusal |
| [x] `An_address_refused_when_the_connection_opens_is_tried_once_and_not_counted` (private literal, `localhost`) | one attempt for each of five sends; another destination is reached | fails | the predicate ignores the check's refusal |
| [x] `A_bypassed_destination_refused_when_the_connection_opens_is_tried_once_and_not_counted` | the same, past the proxy | fails | the same |
| [x] `A_307_to_a_refused_address_is_followed_once` | the redirect, then one attempt | fails | the same |
| [x] `A_host_name_no_lookup_takes_is_tried_once_and_not_counted` (312 characters) | one attempt for each of five sends | fails | `ConnectAsync` lets `ArgumentException` out |
| [x] `A_refused_connection_…`, `An_unreachable_proxy_…`, `A_name_that_does_not_resolve_is_retried_and_counted` | still transient | pass | any inner exception is a refusal; the breaker counts nothing |
| [x] `An_attempt_that_runs_out_of_time_is_retried_and_counted` | the rewritten predicate keeps the timeout | passes | a rejected timeout is not transient |
| [x] `An_attempt_the_client_itself_cancels_is_retried_and_not_counted` | the retry keeps `TaskCanceledException`, the breaker still ignores it | passes | the retry ignores it; the breaker counts it |
| [x] `A_refusal_on_a_retry_ends_the_retries_there` (`503`, `503`, `403`) | three attempts | fails | the predicate ignores the proxy's refusal |
| [x] `ClassificationAndLeakProbes.Http_connect_time_refusal_is_not_retried` | skipped since the proxy change because of this gap; runs again | fails | the predicate ignores the check's refusal |
| [x] `WebSocketTrustedProxyTests.A_destination_the_proxy_refuses_ends_the_send_on_the_first_attempt` (ws, wss, `407`, session socket) | one `CONNECT`, one socket | fails | the new branch in `ConnectPinnedAsync` never applies |
| [x] `WebSocketTrustedProxyTests.After_the_proxy_refused_a_destination_the_next_send_asks_it_again` | a refusal ends one send, not the endpoint | passes | none: a guard on behaviour that did not change |
| [x] `WebSocketTransportBehaviorTests.A_host_name_no_lookup_takes_fails_fast_instead_of_burning_the_reconnect_budget` | one socket | fails (shown by the mutation) | `ConnectAsync` lets `ArgumentException` out |
| [x] `TrustedProxyRouteDriftTests.Both_copies_tell_the_proxys_refusal_from_a_failure_identically` (18 cases) | the two copies stay equal | does not compile | one copy changed |
| [x] `OutboundEndpointGuardLookupRefusalTests.ConnectAsync_refuses_a_name_the_lookup_cannot_take_like_Validate_does` | `TransportException` that names no host | fails | `ConnectAsync` lets `ArgumentException` out |

The two tests for the timeout and `TaskCanceledException` were not in the approved plan. The predicate that
handles them was rewritten and nothing covered them: both mutations stayed green until the tests were added.

- [x] **One existing test changes its expectation.**
      `WebSocketTrustedProxyTests.Reconnects_go_through_the_named_proxy_like_first_connects` answers `403`
      and says "a proxy's refusal is transient". It moves to `502`, which keeps what its name claims. That
      line was the implementers' choice in the proxy change (`todo20261117-212708-transport-explicit-proxy.md`,
      ADV-P8, "Accepted: same as a peer's failure"), not an owner decision.

## Docs

- [x] PRD FR-TRN-08: a refusal is tried once and not counted; how a proxy's status is judged; the SOCKS
      limit; the acceptance column names the new tests.
- [x] PRD FR-TRN-13: "a refusal is never retried" also covers the connect-time check and the proxy's answer.
- [x] `docs/codebase-architecture.md`, "Outbound connections and the trusted proxy": the last known limit
      (a connect-time refusal is retried and counted) is replaced by the rule and the limits above.
- [x] `CHANGELOG.md`, one entry under `[Unreleased]`.

## Public API

No member is added, removed or changed. One published method throws a different type for one input
(`OutboundEndpointGuard.ConnectAsync`, a host name longer than 255 characters).

## Spec

DIDComm v2.1 says nothing about proxies, retries or circuit breakers. Its one rule on a failed send is that
the sender "SHOULD try another endpoint or try delivery at a later time" (routing.md L173). That stays
the caller's choice, as for any `4xx` today.

## Out of scope

- How the breaker is keyed, and its option docs: #131.
- The exception type a caller sees: #132. The predicate reads .NET's own exception, so #132's wrap has to
  stay outside the pipeline.
- Seen and left as it is: a WebSocket peer that answers the handshake itself with `403` is still retried.
  That is the destination's answer, not a refusal by our check or the proxy.

## Verification

- [x] Each test of a refusal fails on `f2cb596` or under its mutation, and passes after.
- [x] QA pass (below).
- [x] Adversarial pass (below).
- [x] Local gate on `5fa02b8`: Release build with warnings as errors; full test suite, no failures (Core 3210
      passed, Mediator 6753, Interop 3254; 17 skipped, none by this change); pack with package validation
      against 1.5.1.
- [x] The same gate again on `b4dfd07`, after the review's fixes: no failures (Core 3211 passed, Mediator 6753,
      Interop 3261; 17 skipped).
- [ ] CI green on the pull request's head (recorded on the pull request).

## QA pass

1,139 cases compared with `f2cb596` (proxy schemes, statuses, credentials, hang-ups, stalls, direct and
bypassed connections, settings at their edges, cancellation, direct push, the session socket). 338 differ,
each one a refusal or a host name the lookup won't take.

| Finding | What became of it |
|---|---|
| A proxy whose own host name is too long to look up counted as a refused destination over HTTP | **Fixed.** `TrustedProxyRoute.From` refuses it like its other invalid values, in both copies (`TrustedProxyRouteDriftTests`, 254 and 255 characters). `TrustedProxy` is unreleased |
| The `TrustedProxy` CHANGELOG entry still said a connect-time refusal is retried and counted | **Fixed**: paragraph removed |
| FR-TRN-13 said a proxy's refusal is never retried, which a SOCKS proxy's is | **Fixed** |
| "Not counted" reads as "no effect"; to Polly it is a good answer | **Wording**: "not counted as a failure, as with a `4xx` from the destination". The detail is in the architecture doc |
| A host that throws our `TransportException` from its own connect callback now has it read as a refusal | First **kept**, because a host that uses the public `OutboundEndpointGuard` there gets the right answer this way. That was wrong, and the review showed it: **fixed** with the mark, which serves both hosts |
| .NET also refuses a name of exactly 255 characters | **Kept**: "longer than 255 characters is refused" is true, and matches the existing wording |

Not covered: a mixed public and private answer inside `ConnectAsync` has no committed test, because that
method has no lookup seam (as before). QA checked it in a patched copy: private addresses are dropped, as before.

## Adversarial pass

The code held: nothing a peer sends (inside a tunnel, through a redirect, through DNS) was read as a proxy's
refusal or got past the outbound check, no message or log line carries anything new, and mixed, half-open
and dispose races on both transports ended cleanly. Three sentences were shown to be false:

| Sentence | What became of it |
|---|---|
| "A name that does not resolve is retried and counted" | **Fixed**: only when the connection opens. The check before a send refuses it at once, as before |
| "The proxy's status is judged as a destination's is", said of both transports | **Fixed**: as the HTTP transport judges it. A WebSocket destination's own `403` is still retried |
| "`407`: the configured credentials were already offered" | **Fixed**: only if the proxy asked for a kind .NET can offer |

Left to #131: "opens after N consecutive failures" in the pipeline's class docs and
`CircuitBreakerFailureThreshold`. It was already wrong on `f2cb596`: one good answer in the window keeps the
breaker closed.

Not covered by either pass: real DNS, Linux and Windows (CI runs the tests on both), NTLM and Negotiate
proxy authentication.

## Review of the pull request

Review 6537157452 on `057cf85`. Both findings were reproduced there first.

| Finding | What became of it |
|---|---|
| Medium: any `TransportException` from a host's own connect callback was read as a refusal and no longer retried. On `f2cb596` it was | **Fixed** with the mark (design point 3). `A_transport_failure_of_the_hosts_own_callback_is_retried` and `A_lasting_transport_failure_of_the_hosts_own_callback_is_retried_and_counted` fail on `057cf85`. `A_refusal_by_the_public_guard_in_the_hosts_own_callback_is_tried_once_and_not_counted` keeps the other side |
| Test gap: the SOCKS test passes when the stand-in only hangs up | **Fixed in part, finished in the second review below.** `StandInProxy.WaitForAnswersAsync` completes when the responder has returned and throws what a responder threw. The same gap was in the `408`/`502`/`503`/`504` test and in the retried rows of the 14 statuses; they wait for the answers now too |
| `407` was covered as a bare status only | **Covered** for both transports: credentials, a Basic challenge, a second `407`. Two `CONNECT`s, one attempt |

- **The WebSocket transport has no such over-match.** It marks the refusal in its own connect callback,
  around the guard's call alone. A host's `Connect`, or the callback of a handler that `Connect` brings, never
  gets there: `A_transport_failure_of_the_hosts_own_Connect_uses_the_reconnect_budget` passed before the
  fix too. For the same reason a host's `Connect` that calls the public guard itself still spends the
  budget on its refusal (measured: 4 attempts with 3 reconnects), as on `f2cb596`. Not changed here.
- **Mutations run**, each red in the tests meant for it: the type instead of the mark; no check of the
  mark; either refusal unmarked; `Validate` marked too; the SOCKS responder unset, or failing before its
  reply; a stand-in that hangs up on `CONNECT`; `407` as transient on either transport; a
  `TransportException` not retried over WebSocket.

### Second review

Review 6537434171 on `6af8c49`: findings 1 and 3 confirmed as fixed. One gap was left in the tests: the
stand-in took "the responder returned" for "the answer was written". With the SOCKS reply deleted, or its code
changed from 2 to 0, the test still passed. Both reproduced there first. No production code changes.

- **Fixed.** The stand-in records the bytes of a responder's last write, once the write has completed.
  `WaitForAnswersAsync` returns them, and fails when a responder wrote nothing or threw. The SOCKS test expects
  four replies with code 2, and code `0x02` in what the client reports, so a record without a write is noticed too.
  The test of the 14 statuses also compares the status the client reports.
- **Each mutation alone, ten runs:** reply not written, code 0, a reply write that fails, and a record made
  before a reply that is never written: red 10 of 10. Restored: green 10 of 10.
- **The same gap in the other tests of this change**, checked by deleting each responder's last write:

| Responder | On `6af8c49` | Now |
|---|---|---|
| SOCKS reply | still green | red |
| Answer to a forwarded `POST`, rows `408`, `500`, `502`, `503`, `504` of the 14 statuses | still green | red |
| WebSocket `After_the_proxy_refused_a_destination_the_next_send_asks_it_again`, the first `403` | still green | red: the test checks why the first send failed |
| Answer to a `CONNECT` (`403`, `407`, `408`, `502`, `503`, `504`, the 14 statuses, the refusal on a retry) | red | red |
| Answer to a forwarded `POST`, the other nine rows and every accepted send | red | red |
| `407` with credentials, HTTP and WebSocket: both answers, or the second only | red | red |
| `307` to a refused address | red | red |
| WebSocket refused destination (four rows), reconnects (`502`), the tunnelled peer's `101` | red | red |

`ClassificationAndLeakProbes.Http_connect_time_refusal_is_not_retried` expects that nothing reaches its
stand-ins, so there is no answer to check.

## Who decided what

- **The coordinator:** the connect-time refusal moves here from #131.
- **Ours, approved by the owner with the plan** ("plan for #129 approved", 2026-12-28): `407` as final;
  SOCKS left as it is and documented; a host name over 255 characters as a refusal, with the exception
  type `ConnectAsync` throws for it; the WebSocket transport's part, with the one test that moves from
  `403` to `502`.
- **Ours:** everything else in this plan.
