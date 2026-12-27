# A forward is lost when its sender hangs up right after the 202

Branch: `fix/forward-ack-client-close`, from `main` at `209036e`. Found through CI run 52151022625 on
`main` (PR #148 merge), which failed
`WebSocketAcknowledgementMailboxTests.A_single_FetchAsync_then_an_immediate_container_dispose_leaves_the_mailbox_empty_when_dispose_returns`
at its precondition: 1 queued message expected, 0 found. The owner asked on 2026-12-27 to fix the CI
issues.

## Cause

The mediator relays a forward only after its `202` has been handed to the server
(`HttpResponseAcknowledgement`). The steps are:

1. `Response.CompleteAsync()` sends the `202`. The sender can read it from this moment.
2. `HandedOver()` marks the forward acknowledged, a few microseconds later.

If the sender closes its connection between 1 and 2, Kestrel cancels `RequestAborted`.
`OnRequestAborted` then cancels the acknowledgement, and the forward is dropped as
`Dropped-Unacknowledged`. The sender holds a `202` and the message is gone.

The class already covers this gap for its deadline ("a write that finished a moment before the deadline
fired wins even if its continuation has not run yet"), but not for a client that hangs up. `HandedOver`
has the same gap: it cancels when `RequestAborted` is already cancelled.

Only an empty response over HTTP/1.1 is exposed. Kestrel stops `RequestAborted` from firing once it
writes the last byte of a body, a chunked response or an HTTP/2 response (`CheckLastWrite`,
`WriteSuffix`), but an empty `202` with `Content-Length: 0` passes neither.

## Evidence

| Check | Result |
|---|---|
| The failing test's own flow, server paused after `CompleteAsync` until the hang-up is seen (Kestrel, macOS) | client got `202`, 0 queued, log "the transport did not acknowledge it; not relayed" |
| Same flow, no pause | 1 queued |
| No pause, two-CPU Linux containers, 27,009 posts that got a `202` and then hung up | 2 `Dropped-Unacknowledged` |

Not in a published version: `ForwardHandler` and `HttpResponseAcknowledgement` are newer than 1.5.1.

## Fix

In `src/DidComm.AspNetCore/HttpResponseAcknowledgement.cs` only. Decide by when the server took the
response, not by when our next line runs:

- [ ] 1. Record, under the existing lock, that the completion is about to start. An abort seen before
  that point cancels, as today.
- [ ] 2. An abort after the completion has finished is ignored: the server took the `202`, so the
  forward is relayed.
- [ ] 3. An abort while the completion is still waiting (a client that does not read) cancels, as today.
- [ ] 4. An abort during the `CompleteAsync()` call itself is settled when the call returns: finished
  means taken, still waiting means cancelled.
- [ ] 5. `HandedOver` no longer cancels because `RequestAborted` is set by then.

When the server cannot tell whether the sender got the `202`, this relays. The worst case is a
duplicate if the sender retries, which the design already accepts (D4b); dropping loses the message.
The 10-second deadline and the 1,024-forward bound do not change.

## Tests

- [ ] 6. Kestrel, deterministic: hold the server after `CompleteAsync` until the hang-up is seen. The
  forward is relayed exactly once. It must fail without the fix.
- [ ] 7. `HttpResponseAcknowledgementTests`: one test per case in 1 to 5, plus a failed write and the
  deadline firing around an abort.
- [ ] 8. Existing tests stay unchanged, above all D4a, D4c and D4e (an abort before the `202` never
  relays) and the deadline tests.
- [ ] 9. Rerun the two-CPU Linux probe with at least 100,000 posts. At the old rate about 7 would be
  dropped; expect 0.

## Finish

- [ ] 10. Update the class remarks, `docs/codebase-architecture.md` (forward acknowledgement) and
  `CHANGELOG.md`.
- [ ] 11. Warnings-as-errors build, full test suite, samples, then a PR. The owner merges.

## Other CI failures checked

- **Nightly live interop, red since 2026-12-10:** `NU1903` on `Microsoft.Bcl.Cryptography` 10.0.2,
  fixed by PR #148. A manual run after it passed (52152982570). Nothing to change.
- **PR #147 (outside contributor):** the same `NU1903`, because its branch is older than #148. It needs
  `main` merged into it.
- **Live interop, 2026-12-05:** Maven Central answered 429. Already tracked as #137.

## Review

(to be filled in)
