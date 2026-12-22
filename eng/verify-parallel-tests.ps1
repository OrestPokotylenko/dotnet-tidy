# Run from the repository root after a Release build.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

function Invoke-ParallelTests([switch]$Coverage) {
    $options = @(if ($Coverage) { '--coverage' })
    dotnet run --file eng/test.cs -- 4 @options | Tee-Object -Variable log | Out-Host
    $path = $log | Where-Object { $_.StartsWith('Results: ') }
    return $path.Substring('Results: '.Length)
}

function Get-TestCases($Files) {
    foreach ($file in $Files) {
        [xml]$report = Get-Content -LiteralPath $file -Raw
        foreach ($test in $report.SelectNodes('//test')) {
            @($test.type, $test.method, $test.name, $test.result, $test.reason) | ConvertTo-Json -Compress
        }
    }
}

function Get-Coverage($Files) {
    # Independently union covered locations across the ordinary per-project reports.
    $locations = [Collections.Generic.Dictionary[string,bool]]::new([StringComparer]::Ordinal)
    foreach ($file in $Files) {
        $modules = Get-Content -LiteralPath $file -Raw | ConvertFrom-Json -AsHashtable
        if (!$modules.Contains('DotnetTidy.Core.dll')) { throw "Missing Core coverage in $file" }
        foreach ($module in $modules.GetEnumerator()) {
            foreach ($doc in $module.Value.GetEnumerator()) {
                foreach ($type in $doc.Value.GetEnumerator()) {
                    foreach ($method in $type.Value.GetEnumerator()) {
                        $prefix = $module.Key, $doc.Key, $type.Key, $method.Key -join "`0"
                        foreach ($line in $method.Value.Lines.GetEnumerator()) {
                            $key = "$prefix`0L`0$($line.Key)"
                            $locations[$key] = $locations[$key] -or $line.Value -gt 0
                        }
                        foreach ($branch in $method.Value.Branches) {
                            $key = $prefix, 'B', $branch.Line, $branch.Offset, $branch.EndOffset,
                                $branch.Path, $branch.Ordinal, $branch.IsReachable -join "`0"
                            $locations[$key] = $locations[$key] -or $branch.Hits -gt 0
                        }
                    }
                }
            }
        }
    }
    if (!$locations.Count) { throw 'No coverage locations found.' }
    return $locations
}

function Compare-TestRuns($Reference, $Plain, $Instrumented) {
    $reports = @(Get-ChildItem -LiteralPath $Reference -Filter '*.xunit.xml')
    $coverage = @(Get-ChildItem -LiteralPath $Reference -Filter 'coverage*.json')
    if ($reports.Count -ne 3 -or $coverage.Count -ne 3) { throw 'Expected one XML and coverage report per project.' }
    $expected = Get-TestCases $reports.FullName
    foreach ($run in $Plain, $Instrumented) {
        $actual = Get-TestCases "$run/results.xml"
        $difference = Compare-Object $expected $actual -CaseSensitive
        if ($difference) {
            $difference | Out-Host
            throw "Test identities, theory arguments, outcomes or skips differ in $run."
        }
    }

    $baseline = Get-Coverage $coverage.FullName
    $candidate = Get-Coverage "$Instrumented/coverage.json"
    if ($baseline.Count -ne $candidate.Count) { throw 'Coverage inventory size differs.' }
    foreach ($entry in $baseline.GetEnumerator()) {
        if (!$candidate.ContainsKey($entry.Key) -or $candidate[$entry.Key] -ne $entry.Value) {
            throw "Coverage differs at $($entry.Key.Replace("`0", ' / '))"
        }
    }
    Write-Host "Matched $($expected.Count) test cases and $($baseline.Count) coverage locations."
}

dotnet run --file eng/verify.cs

# Exercise real restore, build and pack commands with an SDK-hostile inherited temp path.
# Only this child gets the override. The workspace must still use its own feed and cache.
$special = [IO.Directory]::CreateTempSubdirectory('tidy #,semi;literal%2C-')
try {
    $probe = Start-Process dotnet -NoNewWindow -Wait -PassThru -Environment @{
        TEMP = $special.FullName
        TMP = $special.FullName
        TMPDIR = $special.FullName
        DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'
    } -ArgumentList @(
        'test', 'tests/DotnetTidy.IntegrationTests/DotnetTidy.IntegrationTests.csproj',
        '-c', 'Release', '--no-build', '--minimum-expected-tests', '2', '--filter-method',
        'DotnetTidy.IntegrationTests.Evaluation.ProjectEvaluationSmokeTests.RestoreAndEvaluate_WithIsolatedFeed_ReturnsPackageMetadata',
        'DotnetTidy.IntegrationTests.Analysis.Roslyn.AssemblyUsageAnalyzerTests.AnalyzeAsync_WithPackageContainingMultipleAssemblies_TracksEachAssembly'
    )
    if ($probe.ExitCode -ne 0) { throw 'SDK workspace path regression.' }
}
finally {
    $special.Delete($true)
}

$reference = Join-Path $PWD "artifacts/test-runs/reference-$([guid]::NewGuid())"
dotnet test -c Release --no-build --no-ansi --no-progress --report-xunit-xml `
    --coverlet --coverlet-output-format json --results-directory $reference
$plain = Invoke-ParallelTests
$instrumented = Invoke-ParallelTests -Coverage
Compare-TestRuns $reference $plain $instrumented
