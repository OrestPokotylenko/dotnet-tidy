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

Restore the selected projects before analysis. DotnetTidy does not implicitly
restore dependencies or run a full SDK build.

## Usage

```text
dotnet-tidy [options]

--check                Run analysis using CI-oriented exit codes.
--diff                 Unavailable in the analysis-only Alpha.
--project <project>    Analyze a C# project file.
--solution <solution>  Analyze a .sln or .slnx solution.
--context <pair>       Analyze "configuration|platform". Repeat for more pairs.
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

### Selecting configurations and platforms

Without `--context`, DotnetTidy uses each project's defaults. To analyze specific
pairs, quote each value so the shell passes the pipe character through. Supply
one pair per occurrence. Custom names are supported.

```shell
dotnet-tidy --project src/App/App.csproj --context "Production|arm64"
dotnet-tidy --solution App.slnx --context "Debug|Any CPU" --context "Release|x64" --check
```

For a standalone project the supplied configuration and platform become
MSBuild properties. Spelling matters, including the space in `Any CPU`.
For a solution, each pair selects a solution configuration. Its project mappings
determine which projects participate and their effective configurations and
platforms. Equivalent solution aliases such as `Any CPU` and `AnyCPU` share one
observation when they resolve unambiguously to the same selection. The report
shows each distinct request and its effective mapping.

DotnetTidy combines observations for each declaration across the requested
contexts. Repeating an identical pair has no additional effect. A missing or
unsupported context leaves successful observations visible and makes coverage
incomplete. A project excluded by the solution needs no analysis for that
selection. Each selection still needs at least one successfully analyzed project.

Restore with matching properties when configuration or platform affects
dependencies. For example, before the standalone invocation above, run
`dotnet restore src/App/App.csproj -p:Configuration=Production -p:Platform=arm64`.
For multiple pairs, every required assets file and generated NuGet import must
be available together. If one restore overwrites another pair's incompatible
outputs, use separate intermediate paths or analyze each pair after its restore.
Missing, inconsistent or changing inputs can prevent verification.

**Structural coverage** is complete only for the requested contexts when
their mappings, restored inputs, compilation observations and project references
have been verified. This includes supported reference chains and diamonds.
An excluded or external solution dependency, incompatible child mapping,
unverifiable edge metadata or inconsistent compiler inputs can prevent coverage.
Use `--verbose` to inspect the affected project and context.

**Context-aware analysis is observational.** Design-time analysis and an actual
SDK compilation can differ, for example when custom targets change generated
source. Structural completeness does not establish independent compiler
authority. Removal coverage remains `Incomplete` for explicit requests. Both
coverage values are `Unknown` with project defaults. A successful analysis
does not authorize removal, even when a declaration permits modification.

The ordered NuGet import checks were exercised with .NET SDK `10.0.405`,
NuGet.Build.Tasks `7.9.1` and DotnetTidy's NuGet.Packaging `8.0.1`. For multiple
imports in a group the compatibility checks admit the .NET 10, NuGet restore 7
and NuGet.Packaging 8.0 families. Other combinations within those families
remain unverified. The generated NuGet version marker identifies only the
restore major version.

## Classifications

- `Used`: positive evidence shows compile-time usage, an evaluated MSBuild
  import, or source generator discovery for the project language. A declaration
  can also be the only known direct path to a used transitive dependency.
- `PossiblyUnused`: the analyzed compilation showed no usage, but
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

### Analyzers and build tooling

Verbose output distinguishes analyzer files, references registered with Roslyn
and source generators discovered for the project language. Neither file presence
nor registration proves that a diagnostic analyzer participated. Registered
files can include supporting libraries and analyzers for other languages.
Without independent evidence of usage, a standalone diagnostic analyzer package
may appear as `PossiblyUnused`. Review its diagnostic role before considering
removal.

The [analyzer discovery investigation](https://github.com/OrestPokotylenko/dotnet-tidy/issues/63)
found that an analyzer can declare support for the project language even if
a dependency is missing or its constructor throws. Asking Roslyn for analyzer
instances can run constructors even when it returns no analyzers.
DotnetTidy therefore avoids instantiating
diagnostic analyzers solely for dependency discovery. Normal compilation can
still run source generators.

An import confirms evaluation, and generator discovery confirms availability.
Neither proves execution or the necessity of a direct package declaration.

For multi-targeted projects, an outer-build import is reported once on the
direct declaration or the only direct dependency that supplies the imported
package. This requires complete analysis and consistent ownership across
applicable contexts. Ambiguous ownership is reported as `DTU2015`. Individual
framework results describe only their own evaluations. IDE-only tooling and
test runner discovery can remain invisible to this analysis.

The [future removal policy](https://github.com/OrestPokotylenko/dotnet-tidy/issues/69)
must assess evidence of usage and blockers to removal independently. Registration
alone cannot establish usage of a direct dependency, even if it provides the
only path to a transitive analyzer. Unresolved tooling responsibilities must
block automatic removal. Eligibility must account for all affected transitive
tooling assets across every relevant evaluation context. A successful build
alone cannot establish that removal preserves diagnostic behavior.

## Protecting packages with `.tidyignore`

Place an optional `.tidyignore` beside the selected `.sln`, `.slnx` or
`.csproj`. Automatic discovery and explicit paths use the same rule, even
when you start the command elsewhere. A solution's file applies to every
project it analyzes, including projects outside its directory. Running a
project on its own uses only the file beside that project. DotnetTidy
doesn't search parent directories or merge nested files.

```text
# Keep a specific dependency
Azure.Identity

# Protect a family of packages
Company.*
Vendor.Module?

# Return this package to normal consideration
!Company.Module.Core
```

Rules match entire NuGet package IDs using ordinal case-insensitive comparison.
They apply to direct, transitive and centrally managed packages across all
analyzed contexts. Project and assembly references are outside their scope.
The last matching rule wins. A leading `!` cancels exclusion, even if there
was no earlier match. It never authorizes removal.

- Use UTF-8 with an optional UTF-8 BOM and LF, CRLF or CR line endings.
  Surrounding whitespace, blank lines and lines beginning with `#` after
  trimming are ignored.
- Patterns contain ASCII letters, digits, periods, underscores, hyphens,
  `*` (zero or more characters) and `?` (one character). Stars span periods.
  Consecutive stars behave like one star.
- A bare `!`, repeated negation, inline comments, internal whitespace, paths,
  escaping and character classes are invalid. Git path rules don't apply.

Use a regular file of at most **64 KiB (65,536 bytes)** including the UTF-8
BOM, comments and line endings. A symbolic link to a readable regular file
is supported. A missing entry or empty file excludes nothing. A dangling
link, unreadable file, invalid syntax, malformed UTF-8, oversized file or
incomplete read invalidates the whole policy. Maintenance is blocked and
analysis continues with a `DTA6001` diagnostic.

Directories, pipes and devices are unsupported. DotnetTidy rejects directories,
identified devices and non-seekable streams. Portable file APIs cannot identify
every special file before opening it. Opening a Unix FIFO, for example, can
block before cancellation or the byte limit can take effect. The size limit
doesn't impose a timeout. Avoid changing the file during analysis. Metadata
checks and reading are separate operations and cannot detect every concurrent
replacement or same-size edit.

Exclusions preserve the original classification, including evidence and
modification constraints. They are separate from the classifier's `Ignored`
state. The default report omits excluded `PossiblyUnused` and `SafeToRemove`
findings and marks visible excluded `Unknown` entries. Classification totals
still include excluded declarations. The supplementary excluded count counts
each reported declaration once across its frameworks and runtimes. Use
`--verbose` to see the winning rule, source path and line alongside the
original reasons and contexts.

The Alpha makes no changes. [Removal policies](https://github.com/OrestPokotylenko/dotnet-tidy/issues/69)
must independently establish authoritative analysis and `SafeToRemove`.
[Change planning](https://github.com/OrestPokotylenko/dotnet-tidy/issues/70)
must verify a valid policy, no exclusion, existing modification constraints
and safety across all affected declarations, transitive packages and contexts.
This includes indirect loss of protected transitive packages and changes to
shared Central Package Management (CPM) declarations.

## Check mode and exit codes

Only non-excluded `SafeToRemove` findings under a valid policy trigger a check
finding. `PossiblyUnused` warnings alone never fail a check.

Exit-code precedence is cancellation, argument/target rejection, fatal error,
incomplete project analysis, invalid exclusion configuration, incomplete
requested structural coverage, check finding, then success.

| Code | Meaning |
| ---: | --- |
| 0 | Analysis completed, including all requested structural coverage. No actionable finding failed a check. |
| 1 | Invalid arguments, invalid or ambiguous target, unavailable mode or invalid `.tidyignore` with otherwise complete analysis. |
| 2 | `--check` found at least one non-excluded `SafeToRemove` declaration under a valid policy. |
| 3 | Analysis or requested structural coverage was incomplete. A project or context was missing, unsupported or failed verification. Successful observations are retained. |
| 4 | Fatal SDK initialization or unexpected execution failure. |
| 130 | Analysis was canceled. |

The Alpha has no production `SafeToRemove` rule. A complete check with a valid
policy passes even with `PossiblyUnused` warnings. Unavailable independent
compiler authority alone does not cause exit code 3.

## Analysis scope and limitations

- `.csproj`, `.sln` and `.slnx` targets are supported.
- Only C# projects listed in a selected solution are top-level results.
- With project defaults, referenced projects outside the solution may be loaded to establish dependency
  evidence, but are not presented as independently requested targets.
- Analysis is sequential for deterministic behavior and predictable MSBuild and
  Roslyn resource management.
- Each default or requested context includes declared target frameworks and
  runtime identifiers. Arbitrary property matrices are not enumerated.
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

Licensed under the MIT License.

## Releases

See [the maintainer release guide](docs/releases.md) for version calculation,
tagging, validation-only runs, publishing, and recovery. Public prereleases can
be installed with `dotnet tool install --global DotnetTidy --prerelease` and
updated with `dotnet tool update --global DotnetTidy --prerelease`.
