# DotnetTidy — Engineering Instructions

## Project Overview

DotnetTidy is a standalone .NET CLI tool for dependency hygiene, inspired by `go mod tidy`.

Its purpose is to identify unnecessary dependencies, detect implicit dependency usage, maintain dependency declarations and safely remove confirmed redundant references.

Correctness, safety, deterministic behavior and explainability take priority over aggressive dependency removal.

## Technology Stack

- .NET 10 and C#
- MSBuild and MSBuildLocator
- NuGet APIs
- Roslyn
- System.CommandLine
- xUnit v3
- Microsoft.Testing.Platform
- GitHub Actions

Inspect the existing repository configuration before introducing or updating dependencies.

## Architecture

- `DotnetTidy.Core` contains domain models, dependency evaluation, analysis and modification logic.
- `DotnetTidy.Cli` handles command-line parsing, orchestration, presentation and exit codes.
- Core must not depend on CLI.
- Domain models should remain independent of MSBuild, NuGet and Roslyn implementation types.
- Keep project discovery, evaluation, graph construction, usage analysis, safety classification and dependency modification separate.
- Keep external API interactions within their relevant components.
- Prefer internal visibility unless a public API is required.
- Do not introduce unnecessary interfaces, abstraction layers or design patterns.

## Development Principles

- Inspect existing implementations and conventions before making changes.
- Reuse existing components instead of duplicating functionality.
- Prefer simple, maintainable and explicit solutions.
- Follow SOLID principles where they provide practical value.
- Avoid speculative abstractions and premature optimization.
- Consider algorithmic complexity and unnecessary allocations.
- Use appropriate collections and avoid repeated expensive operations.
- Preserve deterministic behavior wherever possible.
- Keep changes focused on the requested feature.
- Do not perform unrelated refactoring.

## Dependency Analysis and Safety

Dependency removal must be conservative and evidence-based.

- Absence of compile-time usage does not prove that a dependency is unnecessary.
- Account for reflection, dynamic loading, dependency injection, source generators, analyzers, native libraries, runtime assets and MSBuild assets.
- Distinguish declared dependencies from resolved dependencies.
- Distinguish direct references from transitively pinned dependencies.
- Account for conditional references, multi-targeting, runtime identifiers and Central Package Management.
- Never treat incomplete or unavailable analysis as evidence that removal is safe.
- Do not silently ignore unsupported scenarios or analysis failures.
- Do not invent confidence scores or unsupported safety guarantees.
- Preserve explainable evidence for dependency classification.

Use the following classification semantics when implementing dependency analysis:

- `Used`: positive evidence of dependency usage.
- `SafeToRemove`: sufficient evidence under an explicitly supported removal policy.
- `PossiblyUnused`: no detected usage, but removal safety cannot be established.
- `Unknown`: insufficient or incomplete analysis.
- `Ignored`: explicitly excluded from analysis.

Only dependencies classified as `SafeToRemove` may be removed automatically.

Successful compilation and tests alone do not prove runtime safety.

## External APIs

- Verify MSBuild, NuGet and Roslyn API contracts before using them.
- Prefer official APIs over manually parsing internal file formats.
- Verify API availability against the installed package versions.
- Do not assume that an API exists based on naming conventions.
- Respect MSBuild's process-wide initialization requirements.
- Handle incomplete compilations and failed restores explicitly.
- Preserve cancellation support for potentially expensive operations.
- Avoid silently selecting incompatible SDKs or assemblies.

## Dependency Management

- Use Central Package Management.
- Declare package versions in `Directory.Packages.props`.
- Preserve existing transitive pinning configuration unless explicitly requested otherwise.
- Do not introduce dependencies without a clear justification.
- Verify target framework compatibility before updating packages.
- Avoid vulnerable, deprecated or unnecessary dependencies.
- Preserve MSBuildLocator assembly-loading requirements.
- Regenerate affected lock files across the entire solution after dependency changes.
- Never manually edit generated lock files.
- Preserve locked restore in CI.

## Code Quality

- Follow existing `.editorconfig` and repository conventions.
- Preserve nullable reference type safety.
- Treat compiler and analyzer warnings as errors according to repository configuration.
- Do not suppress warnings merely to make builds pass.
- Avoid unnecessary null-forgiving operators.
- Use descriptive names and appropriate visibility.
- Add comments explaining non-obvious decisions rather than restating code.
- Handle errors explicitly and provide actionable error messages.
- Preserve cross-platform compatibility.

## Testing

- Add unit tests for deterministic business logic.
- Add integration tests for interactions with MSBuild, NuGet, Roslyn and real .NET projects.
- Keep unit and integration test projects separate.
- Use real restored projects to verify assumptions about external APIs.
- Keep integration tests deterministic and isolated.
- Prefer local NuGet feeds and locally generated packages over external network dependencies.
- Clean up temporary files and resources.
- Test failure scenarios, edge cases and unsupported configurations.
- Do not weaken existing tests to accommodate incorrect implementations.
- Do not make internal implementation classes public solely for testing.

## Validation

Before completing implementation, run the relevant repository validation commands.

For dependency changes, regenerate lock files:

```bash
dotnet restore DotnetTidy.slnx --force-evaluate
```

Verify formatting, locked restore, build and tests:

```bash
dotnet restore DotnetTidy.slnx --locked-mode
dotnet format DotnetTidy.slnx --verify-no-changes --no-restore
dotnet build DotnetTidy.slnx -c Release --no-restore
dotnet test -c Release --no-build
```

Use the existing test runner configuration and CI conventions when executing individual test suites.

Do not claim that validation passed unless the corresponding commands were successfully executed.

## CI/CD

- Preserve existing reusable workflows and composite actions.
- Preserve locked restore, security auditing, coverage reporting and required CI checks.
- Keep unit and integration test execution independently identifiable.
- Maintain Windows, Linux and macOS compatibility.
- Use least-privilege workflow permissions.
- Do not bypass quality or security checks to make pipelines pass.

## Git and Change Management

- Follow existing branch naming and Conventional Commit conventions.
- Keep changes within the requested feature scope.
- Do not commit generated build artifacts, temporary files or secrets.
- Do not commit, push, merge or modify repository settings unless explicitly requested.
- Preserve unrelated existing changes.

## Task Completion

After completing a task, report:

- Implemented functionality.
- Important architectural decisions.
- Added or updated tests.
- Validation commands and their actual results.
- Known limitations and unresolved issues.
- Any deviations from the requested scope.

Do not conceal failures, unsupported scenarios or assumptions.
