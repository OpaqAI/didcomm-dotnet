# A refused destination is tried once and does not trip the circuit breaker (#129)

Branch: `fix/proxy-refusal-not-retried-129`, from `main` at `f2cb596`. Part of #88. Severity Low.
Status: **plan approved by the owner on 2026-12-28** ("plan for #129 approved"). In progress.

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
   - `407` is final for two reasons. .NET has already answered the challenge with the configured
     credentials when it surfaces, so another attempt sends the same ones. And some egress proxies use it
     to deny a destination: Stripe's Smokescreen answers a denied host with `407`, and `502` or `504` when
     it can't reach it (`pkg/smokescreen/smokescreen.go`, `rejectResponse`).
2. **Where it lives.** `TrustedProxyRoute.IsRefusal(HttpRequestException)`, in both copies of that class
   (HTTP and WebSocket), kept equal by `TrustedProxyRouteDriftTests`.
3. **Our own check's refusal is recognised by type.** An `HttpRequestException` whose `InnerException` is a
   `TransportException`: nothing else in the connect path throws that type. No message text is read.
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

- [ ] `src/DidComm.Transports.Http/HttpResiliencePipelineFactory.cs`: the shared predicate, class docs.
- [ ] `src/DidComm.Transports.Http/TrustedProxyRoute.cs` and
      `src/DidComm.Transports.WebSocket/TrustedProxyRoute.cs`: `IsRefusal`.
- [ ] `src/DidComm.Transports.WebSocket/WebSocketDidCommTransport.cs`: `ConnectPinnedAsync` and the comments
      on `FatalSendException` and the retry predicate.
- [ ] `src/DidComm.Core/Transports/OutboundEndpointGuard.cs`: `ConnectAsync`, its docs.
- [ ] XML docs only: `HttpTransportOptions` (`MaxRetryAttempts`, `TrustedProxy`) and
      `WebSocketTransportOptions` (`TrustedProxy`).

`HttpDidCommTransport.cs` does not change. The `CircuitBreaker*` option docs belong to #131.

## Tests

New HTTP tests go in a new file, `Transports/HttpTransportRefusalTests.cs`. They count attempts and check
that a later send goes out. They don't pin the exception type (#132) or a shared breaker (#131): where a
breaker has to be open, the blocked send goes to the same destination.

| Test | Proves | Mutation that turns it red |
|---|---|---|
| [ ] Tunnel refused with `403` / `407` (`http` proxy; `403` also through `https`) | one `CONNECT` per send with 3 retries set; a later send is accepted with threshold 2 | drop `TrustedProxyRoute.IsRefusal` from the predicate |
| [ ] Tunnel answered `408`, `502`, `503`, `504` | still retried; the next send to that destination is blocked | treat every `ProxyTunnelError` as a refusal |
| [ ] `CONNECT` answer against forwarded answer, over a range of statuses | same number of attempts for the same status | change either rule alone |
| [ ] Refused at connect: private literal, `localhost`, a `307` hop, a bypassed destination | one attempt at the refused address, a later send is accepted | drop the `TransportException` check |
| [ ] Host name of 312 characters | one attempt, a later send is accepted | revert `ConnectAsync` |
| [ ] Name that does not resolve, refused connection, unreachable proxy | still retried and counted | treat any `HttpRequestException` with an inner exception as a refusal |
| [ ] SOCKS5 reply 2 | the documented limit: still retried | treat a tunnel error without a status as a refusal |
| [ ] `ClassificationAndLeakProbes.Http_connect_time_refusal_is_not_retried` | skipped since the proxy change because of this gap; **runs again** | drop the `TransportException` check |
| [ ] WebSocket, proxy answers `403` / `407`, ws and wss, pooled and return-route session socket | one `CONNECT`; after the proxy starts to accept, the next send is delivered | drop the new branch in `ConnectPinnedAsync` |
| [ ] WebSocket, 312-character host name | one socket | revert `ConnectAsync` |
| [ ] `TrustedProxyRouteDriftTests`: both copies classify each status alike | the two copies stay equal | change one copy |
| [ ] `OutboundEndpointGuardLookupRefusalTests`: `ConnectAsync` with such a name | `TransportException` that names no host | revert `ConnectAsync` |

- [ ] **One existing test changes its expectation.**
      `WebSocketTrustedProxyTests.Reconnects_go_through_the_named_proxy_like_first_connects` answers `403`
      and says "a proxy's refusal is transient". It moves to `502`, which keeps what its name claims. That
      line was the implementers' choice in the proxy change (`todo20261117-212708-transport-explicit-proxy.md`,
      ADV-P8, "Accepted: same as a peer's failure"), not an owner decision.

## Docs

- [ ] PRD FR-TRN-08: a refusal is tried once and not counted; how a proxy's status is judged; the SOCKS
      limit; the acceptance column names the new tests.
- [ ] PRD FR-TRN-13: "a refusal is never retried" also covers the connect-time check and the proxy's answer.
- [ ] `docs/codebase-architecture.md`, "Outbound connections and the trusted proxy": the last known limit
      (a connect-time refusal is retried and counted) is replaced by the rule and the limits above.
- [ ] `CHANGELOG.md`, one entry under `[Unreleased]`. Draft:

  > ### Fixed — Transports: a refused destination is tried once and does not trip the circuit breaker (#129)
  >
  > - **Before**, a destination that was refused on principle was treated like a network failure. The HTTP
  >   transport retried it and counted each attempt, so a few sends to it could open the circuit breaker.
  > - **Now** the send fails on the first attempt and is not counted, when the outbound endpoint check
  >   refuses the address as the connection opens, or when your `TrustedProxy` answers the `CONNECT` with a
  >   status such as `403` or `407`. The WebSocket transport no longer spends its reconnect attempts on such
  >   an answer either.
  > - **Still retried and counted:** a `5xx` or `408` from the proxy, a proxy that can't be reached, a name
  >   that does not resolve, a refused connection. A SOCKS proxy's refusal is too, because .NET does not
  >   tell it apart from the proxy's other failures.
  > - `OutboundEndpointGuard.ConnectAsync` refuses a host name the lookup can't take (over 255 characters)
  >   with `TransportException`, as `Validate` does. It threw `ArgumentOutOfRangeException`.
  >
  > Nothing to change in your code.

## Public API

No member is added, removed or changed. One published method throws a different type for one input
(`OutboundEndpointGuard.ConnectAsync`, last CHANGELOG bullet).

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

- [ ] Each new test fails on `f2cb596` (or under its mutation) and passes after.
- [ ] QA pass, then one adversarial pass.
- [ ] Local gate: Release build with warnings as errors, full test suite, pack with package validation
      against 1.5.1.
- [ ] CI green on the pull request's head.

## Who decided what

- **The coordinator:** the connect-time refusal moves here from #131.
- **Ours, approved by the owner with the plan** ("plan for #129 approved", 2026-12-28): `407` as final;
  SOCKS left as it is and documented; a host name over 255 characters as a refusal, with the exception
  type `ConnectAsync` throws for it; the WebSocket transport's part, with the one test that moves from
  `403` to `502`.
- **Ours:** everything else in this plan.
