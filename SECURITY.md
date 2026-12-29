# Security Policy

didcomm-dotnet builds and opens security-critical envelopes: JWE (anoncrypt and authcrypt) and JWS. The cryptographic primitives under them (ECDH-1PU key wrapping, AES-256-CBC-HMAC-SHA512, AES-256-KW, signatures) come from DataProofsDotnet.Jose and NetCrypto; this library chooses the keys, checks whose they are and decides what to accept. Bugs in this code can compromise confidentiality, authenticity, or both. Please read this policy before reporting.

## Supported versions

The most recent minor release receives security fixes.

| Version | Supported |
|---|---|
| `2.0.x` | Yes |
| `1.5.x` and earlier | No. Upgrade to `2.0.x`; the 2.0.0 section of the [CHANGELOG](CHANGELOG.md) says what to do. |

## Reporting a vulnerability

**Do not open a public GitHub issue for security vulnerabilities.**

### How to report

1. Use GitHub's [private vulnerability reporting](https://github.com/OpaqAI/didcomm-dotnet/security/advisories/new), or email the maintainer privately.
2. Include:
   - A description of the vulnerability and its impact
   - Steps to reproduce (a failing test or fixture is ideal)
   - The affected commit/version
   - Your name and contact info for credit, if desired

### What to expect

- Acknowledgement within **48 hours**
- A plan for remediation within **7 days**
- A coordinated-disclosure timeline agreed with the reporter
- Credit in the published security advisory unless you ask to remain anonymous

## Scope

Security issues in any of the following areas are in scope:

- **Cryptographic correctness** — incorrect key agreement, KDF inputs, AEAD tag handling, JWS signature verification, JWE key unwrap, point validation for NIST curves
- **Key material handling** — private-key exposure via logs, exceptions, `ToString()`, or serialization; insufficient entropy in nonce generation; key reuse
- **Envelope / parser attacks** — malformed JWE/JWS that bypasses verification, recipient confusion, header smuggling, algorithm confusion, ZIP-bomb-style payloads
- **DID-resolution trust** — resolution result spoofing, cache poisoning, `serviceEndpoint` injection
- **Routing & mediation** — forward-message tampering, mediator authorization bypass, onion-layer leakage
- **Replay & freshness** — `expires_time` not enforced, `id`-uniqueness not enforced, threading guards bypassable
- **DoS via cryptographic input** — pathological JOSE structures that exhaust CPU or memory beyond `max_receive_bytes` (PRD `FR-API-06` / `FR-TRN-07`)

## Mediator threat model

A mediator built with `AddMediator()` and `MapDidCommMediator` (the `DidComm.Mediator*` packages)
accepts messages from anyone on the internet and keeps them for recipients that enrolled with it.
This is what the library protects, and what it leaves to the host:

- **Who a peer is.** A peer is the sender of an authcrypt envelope, identified by the key that
  encrypted it. Enrolment, registration and pickup requests are acted on only when they are
  authcrypted and fresh: each needs a recent `created_time` and is refused if it is repeated within
  the replay window. A plaintext `from` is never trusted.
- **Ownership is first come, first served.** Nobody has to prove they own a DID before registering
  it. Under the default open enrolment any new DID can get a grant and register any DID that no
  other grant holds, and an `add` tells an enrolled peer whether another grant holds a DID. Hosts
  that serve known wallets only should use an allow-list `IMediationPolicy`.
- **What a stranger can reach without enrolling:** the forward endpoint (always `202`, whether or
  not the recipient is registered), the WebSocket endpoint and the out-of-band invitation.
- **What the library bounds:** message size (`MaxReceiveBytes`), the length of a message's `id`,
  `thid` and `pthid` (512 characters; a longer one is refused at unpack, so the thread state and
  problem-report budgets keyed by them stay small), how long a peer has to deliver
  each WebSocket message (`MessageReceiveTimeout`), queued messages and bytes per
  recipient and per store, grants and registrations, sessions, how long a forward waits for its `202`
  (10 seconds), and an HTTP delivery that is not read within the pickup lease.
- **A forward still waiting for its `202` after those 10 seconds.** On a server that can abort a request,
  such as Kestrel, it is dropped if the `202` has not started, and the request is aborted, so the sender
  knows to send again. If the `202` has started, it is relayed. A server that can't abort, such as AWS
  Lambda's, can still send the `202` later, so there the forward is relayed unless an error was sent. A
  sender that gets no `202` in the end and sends again is then relayed twice. FR-ROUTE-11 in the PRD has
  the exact rule.
- **What the host must bound:** connections, request rates and slow clients, at the edge (a reverse
  proxy, or Kestrel's limits) as for any internet-facing ASP.NET Core service; and durable storage.
  The in-memory stores are for samples, tests and small hosts.
- **Known limits** are documented, with their reasons, in `docs/codebase-architecture.md` (the
  mediator service, pickup and return-route limits): among them at-least-once delivery, and what a
  stranger with many self-made DIDs can occupy under open enrolment.

Report a weakness in any of this privately, as described above.

## Public endpoints

An endpoint anyone can reach (`MapDidCommEndpoint`, `MapDidCommWebSocket`, `MapDidCommMediator`)
needs these limits on top of the library's own:

- **WebSocket connections.** Set Kestrel's `Limits.MaxConcurrentUpgradedConnections` and
  `Limits.MaxConcurrentConnections` (an upgraded connection no longer counts against the second),
  and put a concurrency limiter partitioned by client in front of the WebSocket endpoint: a
  WebSocket holds its permit for its whole life, while a fixed-window limiter counts connection
  attempts, not open sockets. A client refused at the upgrade limit gets `503 Service Unavailable`,
  and the library logs the refusal by exception type only, rate-limited (the first and every 1000th
  at Warning, the rest at Debug). Lower `Limits.MaxRequestBufferSize` (for example to 64 KiB): after a
  connection's first message the library no longer times it, so a peer that stops reading what the
  server sends can leave up to that much of its input buffered per connection, for as long as the
  connection lives.
- **WebSocket messages.** Each must arrive whole within `DidCommReceiveOptions.MessageReceiveTimeout`
  (60 s by default; a new connection's first message is counted from the accept), or the connection
  is closed with 1008. Raise it for peers on slow links rather than turning it off
  (`Timeout.InfiniteTimeSpan`). The client transport has the same setting on
  `WebSocketTransportOptions`.
- **HTTP request bodies.** Raise Kestrel's `Limits.MinRequestBodyDataRate`, for example
  `new MinDataRate(bytesPerSecond: 16 * 1024, gracePeriod: TimeSpan.FromSeconds(5))`; the default
  (240 bytes a second) lets a 1 MiB body take over an hour.
- **Request timeouts.** If you use the request-timeouts middleware, apply it to HTTP endpoints only,
  never through `MapDidCommMediator`'s builder or as the default policy: it replaces
  `HttpContext.RequestAborted`, and cancelling that token ends live WebSocket sessions.
- **Memory.** An unpacked message can take several times its size on the wire: budget memory per
  message being handled at once, not per byte received.
- **Disconnecting peers.** A WebSocket message that has arrived whole is still handled after its
  connection drops, for at most 5 s (the close grace), and less when the host starts to stop.
  Nothing more is read from that connection, so a peer that disconnects can cause one such finish
  per connection. An evicted connection with a message in hand can live up to 10 s: 5 s for the
  peer to answer the eviction, then 5 s to finish. The connection limits above bound how many run
  at once.

An agent that connects out over WebSocket (`DidComm.Transports.WebSocket`, a wallet for example)
waits for its peers when it shuts down. Disposing the transport, or the container that holds it,
sends a close on each open connection and waits for the peer's answer, up to
`WebSocketTransportOptions.SendTimeout` (30 s by default). It is one wait for all connections at
once, not one per connection, and a peer that has not answered by then is cut off. So a peer that
never answers can delay your shutdown by that much, and a very large `SendTimeout` makes the delay
as large. With an infinite or non-positive `SendTimeout`, dispose does not wait for these answers.
Before all that, a send that is still running gets up to `ConnectTimeout` plus `SendTimeout` to finish.

## Out of scope

- Vulnerabilities in upstream dependencies — please report these to the respective project (`DataProofsDotnet.Jose`, `NetCrypto`, `NetDid`, etc.)
- Issues that require physical access to the host machine
- Denial of service through resource exhaustion that is **not** trivially exploitable from a single unauthenticated message
- Misuse-resistance critiques that don't correspond to a concrete exploit (file these as enhancement issues)
- `did:web` resolution — explicitly out of scope by design (PRD DD-08)

## Best practices for users

Consumers of the library should follow these practices:

- **Never log or serialize private key material** — pass keys via `ISecretsResolver` and avoid `ToString()` on key types
- **Keep private keys in an HSM, cloud KMS, or secure enclave in production** — a store whose keys never leave it is connected through `IOpaqueKeyResolver` (`DidComm.Adapters.NetDid` does this for a NetCrypto key store). In-memory key stores are for development and testing only
- **Validate DID Documents from untrusted sources** before trusting `keyAgreement` or `authentication` verification methods (the resolver does signature/log verification; you choose whom to trust)
- **Set `DidCommOptions.MaxReceiveBytes` to what your messages need** — every receive path refuses a larger message; the default is 1 MiB
- **Check `expires_time` again before you act on a stored message** — `UnpackAsync` refuses a message that has already expired, but not one that expires while your application keeps it
- **Act on `from_prior` rotations** — `UnpackAsync` verifies the prior DID's signature and reports the change in `UnpackResult.FromPrior`; your application has to record the new DID and stop using the old one

## Cryptographic-agility commitments

The library implements **only** the algorithm choices specified by DIDComm v2.1. Adding or removing algorithms requires a design discussion — please open an issue rather than a PR. The supported set is documented in PRD §5.

## Coordinated disclosure

If a vulnerability affects the DIDComm specification itself or other implementations (`didcomm-rust`, `didcomm-python`, `didcomm-jvm`), the maintainer will coordinate disclosure with the DIF DIDComm working group and the affected projects before publishing the advisory.
