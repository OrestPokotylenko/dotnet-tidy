# dotnet-tidy

`dotnet-tidy` is an early-development .NET tool for dependency hygiene,
inspired by `go mod tidy`.

The current `0.1.0` release provides the CLI foundation only. Commands print
the selected mode and target; they do not inspect or modify dependencies yet.

## Usage

```text
dotnet-tidy [options]

--check                Check dependencies without modifying files.
--diff                 Preview proposed dependency changes.
--project <project>    Target a project file.
--solution <solution>  Target a solution file.
-v, --verbose          Enable detailed output.
```

Without `--project` or `--solution`, the tool targets the current directory.
`--check` and `--diff` are mutually exclusive, as are `--project` and
`--solution`.

## Development

```shell
dotnet restore DotnetTidy.slnx --locked-mode
dotnet build DotnetTidy.slnx

# Unit tests only
dotnet test tests/DotnetTidy.UnitTests.slnx

# Integration tests only
dotnet test tests/DotnetTidy.IntegrationTests/DotnetTidy.IntegrationTests.csproj

# All tests
dotnet test DotnetTidy.slnx
```

Licensed under the MIT License.
