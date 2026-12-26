# PR #145 re-review

Review authorized by the user; no source, test, or product documentation edits. Prior reviewed head `95e94b09`; new head `9046d008ff2d849b2e691a6e64a5fa9422658b32`; base `667d1d3`.

## Plan
- [x] Read current PR description, review replies, changed-file inventory and commits.
- [x] Inspect all incremental changes; independently trace synchronous/asynchronous signature lookup transitions, error semantics and resource cost.
- [x] Run Core tests and the original allocation reproduction on an isolated snapshot; assess the added regression tests and current CI.
- [x] Decide whether the prior P1 is resolved and whether new concerns block approval.
- [x] Recheck head and post the requested follow-up review; record evidence here.

## Results
- Posted: https://github.com/moisesja/didcomm-dotnet/pull/145#issuecomment-7229683267
- Original P1 fixed: 416,801-byte input now allocates 5,826,896 bytes vs 5,808,936 on main.
- Remaining P1: asynchronous first known-key lookup followed by repeated same-kid signatures refused for `alg=none` still reconstructs/reparses payload for every signature. 256 entries / 299,895 wire bytes: main 2,235,064 allocated bytes; head 490,789,784. Both MalformedMessageException. Production NetDidKeyService; one delayed resolution; no network or cryptographic verification. Process-wide cumulative allocation, separate otherwise idle processes; scratch `/tmp/pr145-early-rejection-probe`.
- Core: 3,021 passed, 5 skipped, zero failed. Current-head CI success. No additional semantic defect found by independent architecture/adversarial review.
- No source, test, or product documentation edits. PR remains open; no merge performed.
