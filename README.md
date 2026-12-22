# dotnet-tidy

`dotnet-tidy` is an analysis-only Alpha .NET tool for dependency hygiene,
inspired by `go mod tidy`.

It evaluates restored .NET projects, maps compile-time assembly usage to
resolved package and project dependencies, and reports conservative dependency
classifications. It does not remove dependencies or edit project files.

## Installation

Build and install the tool from a local package:

```shell
dotnet pack src/DotnetTidy.Cli/DotnetTidy.Cli.csproj -c Release -o artifacts/package
dotnet tool install --global DotnetTidy --add-source artifacts/package --version <version-from-package-filename>
```

For local development, the CLI can also be run directly:

```shell
dotnet run --project src/DotnetTidy.Cli -- --project path/to/App.csproj
```

The selected projects must already be restored. Analysis never runs restore
implicitly.

## Usage

```text
dotnet-tidy [options]

--check                Run analysis using CI-oriented exit codes.
--diff                 Unavailable in the analysis-only Alpha.
--project <project>    Analyze a C# project file.
--solution <solution>  Analyze a .sln or .slnx solution.
-v, --verbose          Include used dependencies, contexts and detailed evidence.
```

Without `--project` or `--solution`, the tool discovers a project or solution
in the current directory. Discovery is intentionally non-recursive. A solution
is preferred over projects; ambiguous targets must be selected explicitly.

Examples:

```shell
dotnet-tidy --project src/App/App.csproj
dotnet-tidy --solution App.slnx --verbose
dotnet-tidy --solution App.sln --check
```

Default output shows project statuses and actionable findings. Use `--verbose`
for used dependencies, evaluation contexts, evidence and diagnostic details.
Interactive terminals use color and symbols where supported. Redirected output
uses plain text with ASCII-compatible status markers. `NO_COLOR` suppresses color.

```text
DotnetTidy 0.1.0-alpha.1

App.slnx - 2 projects

  + App.Core  Complete
  ! App.Cli  Incomplete

Summary
  Used                0
  Possibly unused     0
  Unknown             0

! Analysis incomplete - 1/2 projects complete

Scope: default configuration/platform, declared TFM/RID contexts.
No dependency files modified.
```

`--diff` is retained for command-line compatibility but is rejected because
dependency removal and diff generation are not yet supported.

## Classifications

- `Used`: positive evidence shows compile-time usage, an evaluated MSBuild
  import, or source generator discovery for the project language. A declaration
  can also be the only known direct path to a used transitive dependency.
- `PossiblyUnused`: authoritative compile-time analysis found no usage, but
  static evidence does not establish removal safety. This is a warning.
- `Unknown`: the dependency cannot be classified reliably. An individual
  `Unknown` result does not by itself mean the whole project analysis failed.
- `Ignored`: the declaration was explicitly excluded from classification.
- `SafeToRemove`: sufficient evidence under a supported removal policy. The
  current Alpha policy deliberately produces no results in this category.

`PossiblyUnused` must not be interpreted as permission to remove a dependency.
Runtime loading, reflection, dependency injection, analyzers, source generators,
native assets and MSBuild behavior may not be visible to compile-time analysis.

Verbose output distinguishes selected runtime and native assets from portable
RID candidates. For a concrete RID, DotnetTidy uses NuGet's restored selection,
including any fallback. Simple `NativeLibrary.Load` and `TryLoad` requests use
exact filenames. P/Invoke and assembly-aware overloads also consider naming
variations for Windows, Linux and macOS using the target or candidate RID.
Unknown platforms use exact filenames. A match requires a unique package owner.
The report also identifies direct paths to matching transitive packages.
These matches cannot establish execution, runtime resolution or the necessity
of a direct declaration. DotnetTidy does not invoke load requests.
Computed names, constrained assembly identities and ambiguous package ownership
remain unresolved (`DTU2013`, `DTU2016` and `DTU2017`, respectively).

Verbose output distinguishes analyzer file inventory, registered references and
source generator discovery. Registration alone can include supporting libraries.
DotnetTidy does not instantiate diagnostic analyzers to confirm their role.
An import confirms evaluation, and generator discovery confirms availability.
Neither proves execution or the necessity of a direct package declaration.

For multi-targeted projects, an outer-build import is reported once on the
direct declaration or the only direct dependency that supplies the imported
package. This requires complete analysis and consistent ownership across
applicable contexts. Ambiguous ownership is reported as `DTU2015`. Individual
framework results describe only their own evaluations. IDE-only tooling and
test runner discovery can remain invisible to this analysis.

## Check mode and exit codes

Check mode fails for confirmed `SafeToRemove` results, not for
`PossiblyUnused` warnings. Incomplete analysis never produces a misleading
successful check.

Exit-code precedence is cancellation, argument/target rejection, fatal error,
incomplete analysis, check finding, then success.

| Code | Meaning |
| ---: | --- |
| 0 | Analysis completed; no confirmed removable dependency failed the check. |
| 1 | Invalid arguments, invalid or ambiguous target, or unavailable mode. |
| 2 | `--check` found at least one `SafeToRemove` declaration. |
| 3 | At least one requested project was unsupported, missing, failed or incompletely analyzed. Successful project results are still reported. |
| 4 | Fatal SDK initialization or unexpected execution failure. |
| 130 | Analysis was canceled. |

Because the Alpha policy has no safe-removal rule, a complete check currently
passes even when it reports `PossiblyUnused` warnings.

## Analysis scope and limitations

- `.csproj`, `.sln` and `.slnx` targets are supported.
- Only C# projects listed in a selected solution are top-level results.
- Referenced projects outside the solution may be loaded to establish dependency
  evidence, but are not presented as independently requested targets.
- Analysis is sequential for deterministic behavior and predictable MSBuild and
  Roslyn resource management.
- The project default configuration and platform, all declared target frameworks,
  and declared runtime identifiers are evaluated. Arbitrary property matrices
  are not enumerated.
- One compatible .NET SDK is registered for the process. Projects requiring
  incompatible SDK selections cannot be fully analyzed together.
- Project files, central package declarations and dependency lock files are not
  modified. MSBuild or Roslyn design-time evaluation may create or update
  incidental intermediate files under `obj`.

## Troubleshooting

- **Assets file not found or stale:** run `dotnet restore` for the selected
  project or solution, then rerun the analysis.
- **No compatible SDK:** install an SDK compatible with the repository's
  `global.json` and target frameworks.
- **Incomplete compilation:** resolve compiler and workspace diagnostics shown
  by verbose output. Negative usage evidence is not trusted from an incomplete
  compilation.
- **Multiple targets found:** use `--project` or `--solution` explicitly.

### Windows PATH growth after integration tests

Older integration tests gave each workspace a fresh `DOTNET_CLI_HOME`. During
first use, the .NET SDK could append that workspace's tools directory to the
persistent user PATH. Deleting the workspace left the entry behind. The test
launcher now sets `DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=false` for every child.
The published tool does not create these test workspaces. See [#56](https://github.com/OrestPokotylenko/dotnet-tidy/issues/56).

If you ran affected tests, stop them and back up your original **user** PATH
before editing it. In Windows **Environment Variables**, review **User variables**
→ **Path**. Remove only confirmed obsolete entries matching this entire pattern
under your temporary directory, where the ID is exactly 32 hexadecimal digits.

```text
%TEMP%\DotnetTidy.IntegrationTests\<id>\dotnet-home\.dotnet\tools
```

The temporary directory may appear as an absolute path. Preserve all unrelated
entries, their order, and `%USERPROFILE%\.dotnet\tools`. Leave the system PATH
untouched. Avoid bulk replacements or copying the combined process PATH into
the user PATH. Sign out and back in to refresh inherited values.

## Development

```shell
dotnet restore DotnetTidy.slnx --locked-mode
dotnet format DotnetTidy.slnx --verify-no-changes --no-restore --severity warn
dotnet build DotnetTidy.slnx -c Release --no-restore

# Unit tests only
dotnet test tests/DotnetTidy.UnitTests.slnx -c Release --no-build

# Integration tests only
dotnet test tests/DotnetTidy.IntegrationTests/DotnetTidy.IntegrationTests.csproj -c Release --no-build
```

After the Release build, use `dotnet test -c Release --no-build` for the
standard suite or run the optional local test driver from the repository root.

```shell
dotnet run --file eng/test.cs -- 4
dotnet run --file eng/test.cs -- 1
dotnet run --file eng/test.cs -- 4 --coverage
dotnet run --file eng/verify.cs
```

Four integration workers are recommended locally. Each runs whole classes
in a separate process. Core and CLI each run once alongside them. One worker
runs all three projects sequentially. An optional second number limits the
run in seconds. Use Ctrl+C to cancel. Rebuild after changing test sources.

Each run prints its directory under `artifacts/test-runs`. Successful runs
write combined xUnit `results.xml` and, with `--coverage`, Coverlet
`coverage.json`. Coverage needs extra disk space for private binary copies.
The last command checks process cleanup and report validation using a delayed
child and synthetic reports. The two registry-sensitive tests run only under
the disposable Windows observer. CI uses ordinary `dotnet test`. The parallel
runner is for local use only.

For an optional local comparison, run `pwsh -File eng/verify-parallel-tests.ps1`
from the repository root with PowerShell 7.4 or later. This runs the full suite
three times to compare ordinary test results with four-worker runs with and
without coverage. The coverage comparison checks Core locations. The current
collector reports no separate CLI module.

Licensed under the MIT License.

## Releases

See [the maintainer release guide](docs/releases.md) for version calculation,
tagging, validation-only runs, publishing, and recovery. Public prereleases can
be installed with `dotnet tool install --global DotnetTidy --prerelease` and
updated with `dotnet tool update --global DotnetTidy --prerelease`.
