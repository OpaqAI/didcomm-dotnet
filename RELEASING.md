# Releasing didcomm-dotnet

This is the maintainer runbook for publishing the `DidComm.*` packages to
[NuGet.org](https://www.nuget.org/). Releases are **tag-driven**: pushing a
`vMAJOR.MINOR.PATCH` tag runs [`.github/workflows/release.yml`](.github/workflows/release.yml),
which builds, tests, packs, and pushes every package. Publishing to NuGet is
**irreversible** (packages can be unlisted but not deleted), so the workflow is
gated behind a reviewer-approved environment — see step 2 below.

> **Status:** Published releases to date — `0.1.0-preview.1`, `1.0.0`, `1.1.0`, `1.2.0`,
> `1.3.0`, `1.4.0`, `1.4.1`, `1.5.0`, `1.5.1`, `2.0.0`. The one-time setup below is done (the `nuget-release` reviewer
> gate was added 2026-10-29, before 1.5.0, and Trusted Publishing replaced the stored API key on
> 2026-11-02, before 1.5.1). The publishing policy was replaced on 2026-12-27, when the repository
> moved to OpaqAI, and 2.0.0 was the first release to use the new one. Cutting a release starts at
> [Cutting a release](#cutting-a-release).

---

## What gets published

A `v*` tag publishes all nine packages plus their `.snupkg` symbol packages
(SourceLink + deterministic build are already configured in
[`Directory.Build.props`](Directory.Build.props)):

| Package | Contents |
|---|---|
| `DidComm.Core` | Message model, JWE/JWS envelopes, pack/unpack, routing, rotation, threading, and the built-in protocols (Trust Ping, Discover Features, Empty, Report Problem, Trace, Out-of-Band) |
| `DidComm.Extensions.DependencyInjection` | `AddDidComm(...)` wiring with net-did resolution |
| `DidComm.AspNetCore` | `MapDidCommEndpoint` / `MapDidCommWebSocket` / `MapDidCommOobEndpoint` receive endpoints |
| `DidComm.Transports.Http` | HTTPS sender transport binding |
| `DidComm.Transports.WebSocket` | WebSocket sender transport binding |
| `DidComm.Adapters.NetDid` | Optional bridge from a NetCrypto key store to `ISecretsResolver` and `IOpaqueKeyResolver` |
| `DidComm.Mediator.Client` | The recipient side of a mediator (`MediationClient`, `PickupClient`, `AddMediatorClient()`) and the Coordinate Mediation / Message Pickup message builders and parsers both roles share; what a wallet references |
| `DidComm.Mediator` | Mediator service: Coordinate Mediation 3.0 and 2.0 and Message Pickup 3.0 and 4.0 (mediator role), store and policy contracts, and `AddMediator()` with the delivery pipeline; depends on `DidComm.Mediator.Client` and `DidComm.Transports.Http` |
| `DidComm.Mediator.AspNetCore` | `MapDidCommMediator`: the mediator's HTTP, WebSocket and out-of-band invitation endpoints |

Tests and samples set `IsPackable=false`, so they are never published.

**The packages ship in lockstep.** Every package takes its version from the one tag, and some call
internals of others through `InternalsVisibleTo` — `DidComm.Mediator.AspNetCore` calls internals of
`DidComm.AspNetCore` (the mediator's WebSocket endpoint) and of `DidComm.Mediator`, `DidComm.Mediator`
calls internals of `DidComm.Mediator.Client` (the message helpers both roles share), and
`DidComm.AspNetCore`, `DidComm.Extensions.DependencyInjection`, `DidComm.Transports.Http`,
`DidComm.Transports.WebSocket`, `DidComm.Mediator.Client` and `DidComm.Mediator` call internals of
`DidComm.Core`. An internal call is safe only between packages built from the same commit: always
publish all of them together from one tag, never one package alone.

**Internals-coupled packages depend on each other at an exact version.** Where a package calls
another's internals, its packed dependency on that package is exact (`[2.0.0]`), not a minimum
(`>= 2.0.0`), so an app that mixes versions gets a restore warning (NU1608) or error (NU1107, NU1605) instead
of a `MissingMethodException` at run time. Every other dependency between `DidComm.*` packages stays a
minimum. The `<InternalsVisibleTo>` items in the `.csproj` files are the only list: at pack time
[`Directory.Build.targets`](Directory.Build.targets) makes the dependency on each granting project
exact, then reads the packed `.nuspec` and **fails the pack** if one is missing or not exact, so CI's
pack step and the release workflow both enforce it. (`-p:DidCommSkipFriendPin=true` skips the rewrite;
packing into an empty output directory with it must fail, which shows the check works.)
`ShippedAssembliesListTests` pins the list of coupled pairs, so a new grant between shipped projects
is a deliberate change; say what it does to consumers in the CHANGELOG. The detection works only among packages
packed with this rule (2.0.0 and later): a published 1.5.x package declares a minimum on what is now
an internals edge, so an app mixing it with a later package can restore without a warning. NU1608 is a
warning, so an app that wants a mix to fail the build sets `<WarningsAsErrors>NU1608</WarningsAsErrors>`
(or keeps every `DidComm.*` package on one version through central package management).

**New package ids.** The `DidComm.*` prefix is reserved on nuget.org, and only an account that holds the
reservation can add a new id under it. The publishing policy pushes as `OpaqAI`. On 2026-12-29 nuget.org
refused the three new `DidComm.Mediator*` ids that the workflow pushed, and accepted the same files when
they were uploaded by hand. The log gave no reason; the reservation is the likely one. New versions of
the nine existing packages are not affected, because `OpaqAI` and `moisesja` both own them. To see which
prefixes an account holds, sign in and open **Manage Packages → Reserved Namespaces**.

Before a release that adds a package id:

- Ask account@nuget.org to add `OpaqAI` to the reservation, or plan to upload the first version by hand
  (see [If a package is refused](#if-a-package-is-refused)).
- Set `EnablePackageValidation` to `false` in the new `.csproj`: SDK Package Validation has no released
  version to compare it with. Delete that line when `PackageValidationBaselineVersion` in
  `Directory.Build.props` names the release that first published it.

---

## One-time setup

Do this once per repository (you need **admin** on `OpaqAI/didcomm-dotnet`).

### 1. Create the Trusted Publishing policy

Publishing uses [NuGet Trusted Publishing](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing)
(OIDC), so no API key is stored and none can expire. The `publish` job exchanges a GitHub OIDC token
for an API key that lasts one hour.

The repository moved from `moisesja` to `OpaqAI` on 2026-12-27, and the policy was replaced the same
day, because one that names the old owner no longer matches. What the current setup depends on:

- The `OpaqAI` nuget.org organization owns the packages, together with `moisesja`. A policy covers only
  packages that its owner owns.
- The policy was created from the `moisesja` profile, which `release.yml` names as `user`. If that
  account leaves the `OpaqAI` nuget.org organization, the policy goes inactive.

On nuget.org, click your username → **Trusted Publishing** and add a policy (case-insensitive):

| Field | Value |
|---|---|
| Policy owner | `OpaqAI` |
| Repository Owner | `OpaqAI` |
| Repository | `didcomm-dotnet` |
| Workflow File | `release.yml` (file name only, no path) |
| Environment | `nuget-release` |
| Scope, if offered | **Push new packages and package versions**, glob `DidComm.*` |

Keep the environment set: it means a token is honored only from the environment that requires
approval. A policy covers every package its owner has unless a scope narrows it.

> A policy can start as *temporarily active* for 7 days, usually on private repositories. The first
> successful publish makes it permanent.

### 2. Create the `nuget-release` GitHub Environment

The publish job declares `environment: nuget-release`, so the push **waits for
approval** once that environment has protection rules.

1. Repo **Settings → Environments → New environment** → name it **`nuget-release`**.
2. Add **Required reviewers** (yourself / the release approvers). This is the gate
   that pauses each tag's run until a human approves the irreversible push. The environment lets
   repository admins (today, the OpaqAI organization admins) skip the review.
3. *(Optional)* Under **Deployment branches and tags**, restrict to the `v*` tag
   pattern so the environment can only be used by release tags.

No secret is needed.

---

## Versioning policy

- **SemVer.** A breaking change to the public API needs a new major version. Package
  validation compares each packed package with the previous release and fails on a break
  that is not declared in a suppression file.
- **Tag-driven.** The package version comes from the **git tag**, not a file: a tag
  `vX.Y.Z` is stripped of its leading `v` and passed as `-p:DidCommVersion=X.Y.Z` to
  build/pack. The `<DidCommVersion>` in
  [`Directory.Build.props`](Directory.Build.props) is only the **local dev default**
  for non-tagged builds — you do not edit it to release.
- **Prereleases.** A SemVer prerelease tag (e.g. `v0.1.0-preview.1`, `v0.2.0-rc.1`)
  publishes a NuGet prerelease; consumers must opt in with `--prerelease`.

---

## Cutting a release

1. **Green `main`.** Ensure CI is green on the commit you intend to tag.
2. **Update the CHANGELOG.** In [`CHANGELOG.md`](CHANGELOG.md):
   - Rename `## [Unreleased]` → `## [X.Y.Z] - YYYY-MM-DD` (the release date).
   - Add a fresh empty `## [Unreleased]` above it.
   - Update the link footer: add
     `[X.Y.Z]: https://github.com/OpaqAI/didcomm-dotnet/compare/vPREVIOUS...vX.Y.Z`
     and point `[Unreleased]` at
     `.../compare/vX.Y.Z...HEAD`.
   - Land this through a normal PR (never commit to `main` directly).
3. **Tag the merge commit** on `main` and push the tag:
   ```bash
   git checkout main && git pull --ff-only
   git tag vX.Y.Z
   git push origin vX.Y.Z
   ```
4. **Approve the deployment.** The tag triggers the **Release** workflow. Its `pack` job
   builds → tests → `dotnet pack`, then `publish` pauses on the `nuget-release` environment.
   Open the run (Actions tab or `gh run watch`) and **approve** it. `publish` then logs in
   through OIDC and pushes the packages one at a time, each with its `.snupkg` symbols, new package
   ids first. It skips a version that is already on nuget.org and stops, red, at the first package
   nuget.org does not accept. If `publish` fails, **Re-run failed jobs** repeats it with the same
   packages. A failed login publishes nothing.

### If a package is refused

The job names the package it stopped at. The ones before it are published, the ones after it are not.

- **A new package id:** most likely the reserved prefix ([New package ids](#what-gets-published)).
  Download the `nupkgs` artifact of the same run, and upload every new package at
  <https://www.nuget.org/packages/manage/upload>, the `.nupkg` before its `.snupkg`, signed in as an
  account that holds the prefix. Add the other owner to each, wait until their pages are up, then use
  **Re-run failed jobs** for the rest.
- **An existing package, after an earlier attempt pushed it:** nuget.org takes some minutes to list a new
  version, and refuses the same version until then. Wait until the package page is up, then re-run.
- **Only the `.snupkg` failed:** upload it by hand. A re-run skips the package, and its symbols too.

Don't put `--skip-duplicate` back. It counts every refusal as "already published": the 2.0.0 run was green
with three packages missing.

---

## Post-release verification

- All nine packages have a page for the new version, `https://www.nuget.org/packages/DidComm.Core/X.Y.Z`
  etc., and each lists both `OpaqAI` and `moisesja` as owners. Look at the pages themselves; search lags.
- A scratch project can restore them:
  ```bash
  dotnet new classlib -o /tmp/oob-smoke && cd /tmp/oob-smoke
  dotnet add package DidComm.Core --version X.Y.Z
  ```
- Symbols resolve (step into library code with SourceLink in a debugger).
- Create a GitHub Release from the tag. Use the CHANGELOG section as the notes. If it is long, use
  only its lead and link to the CHANGELOG at the tag: GitHub refuses notes over 125,000 characters.
  Links to headings need the full address there.
- In a pull request, set `PackageValidationBaselineVersion` in `Directory.Build.props` to the new version,
  and delete the `CompatibilitySuppressions.xml` files that declared breaks against the one before.

---

## Rollback / fixing a bad release

NuGet packages **cannot be deleted** once pushed. If a release is broken:

- **Unlist** the version on nuget.org (hides it from search/restore; existing
  pins still resolve) and/or mark it **deprecated** with a message.
- Ship the fix as a new patch release — never re-push the same version.
