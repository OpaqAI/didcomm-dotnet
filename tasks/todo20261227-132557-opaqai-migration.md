# Move didcomm-dotnet to the OpaqAI organization

Branch: `chore/opaqai-migration`, from `main` at `bb1a889`. The owner asked for this directly on
2026-12-27; there is no GitHub issue.

## Goal

Move `moisesja/didcomm-dotnet` to `OpaqAI/didcomm-dotnet`, the way `net-cid`, `crypto-dotnet`,
`net-did` and `dataproofs-dotnet` moved, before the 2.0.0 release. Package ids, namespaces, public
API, version, license and copyright do not change.

2.0.0 should be the first package with the new address, because a published `.nupkg` keeps the
repository URL it was packed with.

## Facts checked (read-only, 2026-12-27)

- `moisesja` is an admin of the repository and of OpaqAI. `OpaqAI/didcomm-dotnet` does not exist.
- No workflow is running. No rulesets, branch protection, webhooks, deploy keys or Pages.
- `nuget-release` environment: reviewer `moisesja`, admin bypass on, no tag restriction.
- Secret scanning and push protection are on. The crypto-dotnet transfer turned both off.
- Private vulnerability reporting is **off**, although `SECURITY.md` sends reporters to it.
- One Actions secret, `NUGET_API_KEY`. No workflow on `main` reads it; the key expired before 1.5.1.
- Three draft security advisories (GHSA-9rqv-9h8f-rh4j, GHSA-r4f3-mc54-x8qf, GHSA-vxqw-6hcx-49hv).
  - After the move the other OpaqAI admin, `joshkrag`, can read them.
  - The siblings' advisories are still there after their moves, but those are published or closed.
    GitHub's transfer page does not mention advisories, so drafts are backed up first.
- PR #147 comes from the fork `Beehtrix/didcomm-dotnet`. GitHub keeps forks attached.
- `moisesja/didcomm-dotnet-fixtures` is the test-vector submodule that all three workflows check out.
  Public, no secrets, no workflows, no open issues.
- nuget.org: the six published `DidComm.*` packages are owned by `moisesja` only. The three
  `DidComm.Mediator*` ids have never been published.

## What breaks if nothing else is done

The nuget.org publishing policy names repository owner `moisesja`. After the move, the release
login no longer matches and fails. Nothing is published in that case, so it is safe, but 2.0.0
cannot ship until phase 4 is done.

## Plan

### Phase 1: transfer (needs the owner's go-ahead)
- [x] 1. Take a fresh settings snapshot of both repositories, and back up the three draft advisories
  outside the repository.
- [x] 2. Transfer `didcomm-dotnet` to OpaqAI.
- [x] 3. Transfer `didcomm-dotnet-fixtures` to OpaqAI (the owner: "test vectors move too").
- [ ] 4. Never create a repository or fork at either old address: that deletes the redirect.

### Phase 2: compare and restore
- [x] 5. Compare settings, issues, assignees, milestones, tags and advisories with the snapshot.
  Restore what the transfer dropped to its earlier value. Ask about anything that cannot be restored
  exactly.
- [x] 6. Turn on private vulnerability reporting, as on crypto-dotnet.
- [x] 7. Delete the expired `NUGET_API_KEY` secret.
- [x] 8. Point local `origin` at the new address (all worktrees share it; no checkout changes).

### Phase 3: pull request on OpaqAI/didcomm-dotnet
- [x] 9. `Directory.Build.props`: `PackageProjectUrl`, `RepositoryUrl`.
- [x] 10. Links to this repository in `CHANGELOG.md`, `CONTRIBUTING.md`, `NOTICE`, `README.md`,
  `RELEASING.md`, `SECURITY.md`, the PRD, the cookbook and `tools/interop-live/README.md`. Old
  `/issues/<n>` links return 404 to signed-out visitors, so redirects are not enough.
- [x] 11. If the fixtures move: `.gitmodules`, the InteropTests project comment, and its links.
- [x] 12. Links to siblings that already moved (net-did, dataproofs-dotnet). `zcap-dotnet` has not
  moved and stays.
- [x] 13. `RELEASING.md` and the `release.yml` comments: the new policy values. `user: moisesja`
  stays; it is the nuget.org profile that creates the policy.
- [x] 14. `README.md`: one line saying OpaqAI sponsors the project, as in the siblings.
- [x] 15. `CHANGELOG.md`: a note about the move under `[Unreleased]`.
- [x] 16. `tasks/` stays as is: dated records.

### Phase 4: nuget.org (only the owner can sign in; before the 2.0.0 tag)
- [x] 17. Add `OpaqAI` as an owner of the six published packages, keep `moisesja`, accept the request.
- [x] 18. Create a Trusted Publishing policy: policy owner `OpaqAI`, repository owner `OpaqAI`,
  repository `didcomm-dotnet`, workflow `release.yml`, environment `nuget-release`, scope "Push new
  packages and package versions", glob `DidComm.*`. The scope must allow new packages because of the
  three mediator ids.
- [x] 19. Delete the old `moisesja` policy.
- [ ] 20. After 2.0.0: check who owns the three new mediator packages and add the missing co-owner.
  NuGet's page does not say who becomes the owner.

### Phase 5: verification
- [x] 21. Warnings-as-errors build, full tests, samples.
- [x] 22. Pack all nine packages; check the address in each nuspec and in SourceLink.
- [x] 23. Fresh clone with submodules from the new address; old address redirects.
- [x] 24. Every rewritten link resolves signed out, or is listed with the reason.
- [x] 25. `git grep moisesja/` outside `tasks/` finds only intended lines.
- [x] 26. CI green on the PR, and one manual live-interop run in the new home. The owner merges.

Trusted Publishing itself cannot be tested before a real release.

## Review

2026-12-27. The owner answered both open questions: "test vectors move too" and "It is OK for joshkrag
to see drafts".

- **Transfer.** Both repositories arrived with their ids unchanged, and the old addresses redirect.
- **Compared with the snapshot.** Nothing was dropped: secret scanning, push protection, the
  `nuget-release` environment, 148 issues and PRs, milestones, tags, labels and the three draft
  advisories all match. The only difference is access: OpaqAI members now have it, and `joshkrag` is
  an admin.
- **Changed on GitHub.** Private vulnerability reporting is on. `NUGET_API_KEY` is deleted; the 1.5.1
  run log confirms it had expired. Only the tags up to v1.5.0 refer to it.
- **Build and tests (macOS, Release).** 0 warnings, 0 errors. 12,968 tests passed, 0 failed, 18
  skipped. All 11 samples exit 0.
- **Packages.** All nine name `OpaqAI/didcomm-dotnet` in the nuspec. SourceLink names it and
  `OpaqAI/didcomm-dotnet-fixtures`, because it also records the submodule.
- **Links.** Every rewritten link resolves signed out, with two notes: the new-advisory form asks for
  a sign-in, and dataproofs GHSA-6fxh-mc39-94vc returns 404 because it was never published.
- **PR #149** merged 2026-12-27 (`eeeb35d`). CI passed on Ubuntu and Windows, and the manual live
  interop run 52152982570 passed.
- **nuget.org.** The owner reported steps 17 to 19 done on 2026-12-27. All six package pages list
  `moisesja` and `OpaqAI`. The policy itself is visible only to its owner, so it was not checked here.
- **Still open.** Step 20, after 2.0.0.
- **Found on the way, not part of this change.** The `main` CI run for the PR #148 merge (52151022625,
  before the transfer) failed one test on Ubuntu:
  `WebSocketAcknowledgementMailboxTests.A_single_FetchAsync_then_an_immediate_container_dispose_...`.
  Its precondition found 0 queued messages instead of 1 after `ForwardHandler.FlushAsync`. The same
  code passed on the PR branch, so it is intermittent.
