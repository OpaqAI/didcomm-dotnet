# Transport hardening before 2.0.0 (epic #88)

Branch `fix/transports-no-cookies`. Opened after #153 and #155 merged. It does not wait for #156: the two share no
source file, only the CHANGELOG.

## Plan

1. **The transports keep no cookies (FR-TRN-15).** Security hardening, tracked privately. DIDComm does not
   use cookies; .NET keeps and sends them by default. `UseCookies = false` on the handlers that the HTTP
   and WebSocket transports build. A host can turn them on again on the named HTTP client.
2. **An `http(s)` or `ws(s)` address without a host is refused (FR-TRN-13, FR-OOB-05).** RFC 9110 §4.2.1:
   such an address is invalid and must be rejected. In `OutboundEndpointGuard` and in
   `OutOfBand.ReadWebRedirect`. Addresses of other schemes may have no host (custom transports).
3. **Three tests no longer depend on the speed of the machine.** Two failed once on CI, neither because of
   the library. The third made a neighbour fail (added after the pull request was opened, found on #156).
4. **Wording asked for in the review of #155:** remembered addresses have a pipeline each, over-long ones
   share one without a breaker.

Approval: the owner approved 1 ("approved, turn cookies off in 2.0.0") and 2 ("approved, refuse
empty-host addresses in the cookie PR"). 3 and 4 are ours.

## Choices of ours

- The guard's part of 2 stays off when `BlockPrivateNetworks` is `false`: that switch is documented to turn
  the whole guard off. The transports check for a host themselves, whatever the switch says. (At first they
  did not; the review of #157 found it.)
- Any scheme but `http`, `https`, `ws` and `wss` may have no host, because the check also sees the
  addresses of custom transports.
- One pull request for the four parts: each is small, and they touch the same files.

## Steps

- [x] 1: code, `TransportCookieTests`, PRD, architecture map, CHANGELOG
- [x] 2: code, tests in `OutboundEndpointGuardTests`, `OutOfBandTests` and `HostlessAddressTests`, PRD, architecture map, CHANGELOG
- [x] 3: `PickupV4*` tests and the drain test of `WebSocketTransportBehaviorTests`
- [x] 4: `docs/codebase-architecture.md`, `HttpResiliencePipelineFactory`
- [x] Mutations: each part's change taken out turns its tests red
- [x] Merge `main` after #153
- [x] Full gate (Release build with warnings as errors, all tests, pack)
- [ ] Pull request, CI, external review

## Review

**Gate on `4124772`** (`main` at `e56b481` merged in): Release build with warnings as errors clean; Core 3254,
Mediator 6755, Interop 3480 passed, 16 skipped, 0 failed; all nine packages pack, with the API compatibility
check of the six published ones.

- **The merge** had two text conflicts, in the CHANGELOG and the architecture map. In `OutOfBand.cs` the change
  of #153 (the URL is read through `UntrustedUri`) and ours (no host, no redirect) stand one after the other.
- **No separate QA and adversarial agents** ran on this branch, because the changes are small. Each part was
  taken out again to see its tests fail; the external review follows.
- **The third test of part 3:** `Concurrent_flood_does_not_trigger_an_eviction_storm` ran eight busy loops on
  the shared thread pool. In CI run 52425532933 (Windows) no Core test finished for 10 s meanwhile, and
  `ForwardHandlerDiTests` ran out of its limit. The loops now have threads of their own. Measured with the
  same loops outside the test run, on 4 processors: other work waited up to 1063 ms for a pool thread before,
  1 ms now.
- **`main` merged in again after #156** (`79a8d3a`): one conflict, in the CHANGELOG, both entries kept. The
  entry of #126 now says when two copies of one message are returned once, as the approving review of #156
  asked (review 6538877323).

### Review of #157, round 1 (6539111346 on `87a3b63`)

- [x] **P2: with `BlockPrivateNetworks = false`, a send to an address without a host could still succeed.**
      Through a `TrustedProxy` that answered `202`, the send was reported as accepted, also after a 307. The
      question "does this address have a host" is now `OutboundEndpointGuard.RequireHost`, separate from the
      policy. Both transports ask it before every request, a WebSocket `Connect` delegate of the host included.
- [x] **P2: `ReadWebRedirect` read the host as written, not in its wire form.** It now asks
      `RequireHost` and reads the host with `WireHost`, as the outbound guard does. PRD FR-OOB-05, the XML docs and the CHANGELOG say that DNS
      names are not looked up.
- [x] **Found while fixing it:** the parser refuses `http://./`, but not with an invisible character in front of
      the dot. Such a host names nothing either, so it counts as none. A scan of all one-character hosts and the
      pairs of 33 invisible or dot-like characters found no other host that is empty in only one form.
- [x] A host without a wire form is left to the client, which fails on it with its own error
      (`A_send_to_a_host_without_an_ASCII_form_fails_with_the_clients_own_error`, #131).
- [x] Each part taken out again: the transport checks turn 3 (HTTP), 1 (HTTP after a 307) and 3 (WebSocket)
      tests red, the wire form 5, the lone dot 2.
