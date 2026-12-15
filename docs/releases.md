# Maintainer release guide

The root `version.json` controls versions. NBGV calculates the prerelease
number from Git version height. It is not derived from the branch name or a
release tag. The first commit containing a new version configuration begins a
new height series; use the actual calculated value rather than assuming it is
1. Builds on `main` and matching `v` tags have a public package version.
Development branches carry a commit ID suffix, which prevents collisions with
public packages. The CLI banner and package both use NBGV's NuGet package
version; the assembly informational version also carries NBGV's commit
metadata. With the current uncommitted `version.json`, local NBGV reports
`0.1.0-alpha.0.gd473baeb78` for a nonpublic build and `0.1.0-alpha.0` with
`PublicRelease=true`. The corresponding public assembly informational version
is `0.1.0-alpha.0+d473baeb78`; the `+` portion records the commit and is
not part of the NuGet package version or CLI `--version` output. The first
committed version must be measured again;
the height can change when `version.json` is committed. A full history checkout
is required for reliable height calculation. Rebuilding the same commit with
the same history and public-release context yields the same calculated version.

In a disposable Git repository using NBGV 3.10.94, the first committed Alpha
version produced `0.1.0-alpha.1` on `main`. One development commit produced
`0.1.0-alpha.2.gaab839eabd` on `develop`. Committing
`0.1.0-beta.{height}` produced `0.1.0-beta.1` in public-release mode;
committing stable `0.1` produced `0.1.1`, followed by `0.1.2` after one more
commit. These illustrate NBGV behavior, not the future heights or hashes of
this repository. Release tags use the calculated public version of their
commit, for example `v0.1.0-alpha.1` for the first example.

## Select and validate a release

Fetch full history and select a commit already reachable from `main`. With a
clean checkout of that commit, calculate its public version:

```shell
dotnet restore DotnetTidy.slnx --locked-mode
dotnet msbuild src/DotnetTidy.Cli/DotnetTidy.Cli.csproj -target:GetBuildVersion -getProperty:NuGetPackageVersion -property:PublicRelease=true -verbosity:quiet
```

The release tag is `v` followed by that exact output, for example
`v0.1.0-alpha.7`. Before tagging, run the **Release** workflow with
`workflow_dispatch` on the intended ref and enter that output as
`expected-version`. This path performs quality, test, package, and three-OS
smoke checks without publishing or creating a GitHub Release. Its smoke jobs
install the validated artifact using a local-only NuGet source and analyze a
restored project. To release, create and push the tag on the
same commit:

```shell
git tag v0.1.0-alpha.7 <commit-sha>
git push origin v0.1.0-alpha.7
```

Only a tag push triggers publishing. The workflow rejects malformed tags,
version mismatches, and commits outside `main`. The `nuget-release` environment
and NuGet Trusted Publishing policy supply the publishing authority; no
permanent NuGet API key is used.

## Change release series

Commit a change to `version.json` before the desired release commit. Set
`version` to `0.1.0-beta.{height}` for Beta. Set a two-component version such
as `0.1` for the stable line so Git height supplies the public patch number;
inspect the resulting number before tagging. For a new minor or major series,
change the numeric base and commit it. Changing the tag alone never changes
the package's maturity or version. After a release, advance the version line
before accepting work for the next series.

## Recover from failure

The pipeline keeps its validated package artifact for 30 days. A failed-job
rerun uses the original package artifact; a full rerun builds and validates
a new artifact under a new attempt-specific name. GitHub keeps the original
event SHA and ref for reruns, and the workflow rechecks the remote tag before
publishing or completing the release. If the version already exists on
NuGet.org, the publishing job compares its package contents with the validated
artifact and skips the push only on a match. NuGet.org adds a repository
signature, so the ZIP files themselves are expected to differ. NuGet indexing
may lag after a successful push; an immediate rerun can fail with a duplicate
push until the existing version is available for comparison. Wait for indexing
and rerun again rather than bypassing package identity checks. The GitHub
Release step creates the release or uploads a missing package asset. If the
asset already exists, it must match the validated artifact byte-for-byte;
different assets are never replaced automatically. If either the NuGet package
or GitHub asset differs, stop and investigate; do not move or reuse the tag. If the
artifact has expired, rebuild and validate the same tagged commit, verify the
package against the NuGet copy, then complete the GitHub Release manually.

NuGet publication and GitHub Release creation are separate services and
cannot be made atomic. A successful NuGet push followed by a failed GitHub
Release therefore requires the recovery process above.

## Install prereleases

```shell
dotnet tool install --global DotnetTidy --prerelease
dotnet tool update --global DotnetTidy --prerelease
```
