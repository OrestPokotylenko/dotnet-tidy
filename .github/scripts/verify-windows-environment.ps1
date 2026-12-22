param([switch]$VerifyParallel)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

if (!$IsWindows -or $env:RUNNER_KIND -ne 'github-hosted') {
    throw 'This check requires a disposable GitHub-hosted Windows runner.'
}

function Get-PersistentEnvironment {
    foreach ($path in 'HKEY_CURRENT_USER\Environment', 'HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Session Manager\Environment') {
        $key = Get-Item -LiteralPath "Registry::$path"
        try {
            foreach ($name in ($key.GetValueNames() | Sort-Object -CaseSensitive)) {
                [ordered]@{
                    Scope = $path
                    Name = $name
                    Kind = $key.GetValueKind($name)
                    Value = $key.GetValue($name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
                }
            }
        }
        finally {
            $key.Dispose()
        }
    }
}

# Keep raw values in memory. Never print a diff or write environment values back.
$baseline = Get-PersistentEnvironment | ConvertTo-Json -Depth 5 -Compress
function Assert-PersistentEnvironment {
    $current = Get-PersistentEnvironment | ConvertTo-Json -Depth 5 -Compress
    if (![string]::Equals($baseline, $current, [StringComparison]::Ordinal)) {
        throw 'Persistent Windows user or machine environment changed.'
    }
}

try {
    # Give only the test apphost a conflicting inherited value, never the outer SDK.
    $app = Join-Path (Split-Path $env:TEST_TARGET) "bin/$env:BUILD_CONFIGURATION/net10.0/DotnetTidy.IntegrationTests.exe"
    $tests = Start-Process -FilePath $app -NoNewWindow -Wait -PassThru -Environment @{
        DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'true'
        DOTNET_TIDY_VERIFY_WINDOWS = '1'
        MSBUILDDISABLENODEREUSE = '1'
    } -ArgumentList @(
        '-class', 'DotnetTidy.IntegrationTests.Infrastructure.DotnetCommandTests',
        '-class', 'DotnetTidy.IntegrationTests.Infrastructure.WindowsEnvironmentTests',
        '-failSkips'
    )
    if ($tests.ExitCode -ne 0) { throw 'Windows environment regression tests failed.' }
    Assert-PersistentEnvironment

    if ($VerifyParallel) {
        & "$PSScriptRoot/verify-parallel-tests.ps1"
    } else {
        dotnet test $env:TEST_TARGET --configuration $env:BUILD_CONFIGURATION --no-build --minimum-expected-tests 1
    }
    Assert-PersistentEnvironment

    # Exercise the published version investigated in #56 in a separate tool directory.
    $root = Join-Path $env:RUNNER_TEMP 'dotnet-tidy-56'
    $tools = Join-Path $root 'tools'
    $project = Join-Path $root 'Smoke.csproj'
    $solution = Join-Path $root 'Smoke.slnx'
    $version = '0.1.0-alpha.4'
    dotnet tool install DotnetTidy --version $version --tool-path $tools --source https://api.nuget.org/v3/index.json
    dotnet new classlib --name Smoke --output $root --framework net10.0 --no-restore
    Set-Content -LiteralPath $solution -Value '<Solution><Project Path="Smoke.csproj" /></Solution>'
    dotnet restore $project
    Assert-PersistentEnvironment

    $tool = Join-Path $tools 'dotnet-tidy.exe'
    if ((& $tool --version) -cne $version) { throw 'Unexpected published tool version.' }
    foreach ($iteration in 1..2) {
        & $tool --project $project --check
        & $tool --solution $solution --check
        Assert-PersistentEnvironment
    }
}
finally {
    Assert-PersistentEnvironment
}
