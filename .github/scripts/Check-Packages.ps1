#Requires -Version 7.2
$ErrorActionPreference = 'Stop'

function Assert-PackageReport($Report, $Solution) {
    if ($Report.version -ne 1 -or !$Report.projects -or $Report.logs) {
        throw 'NuGet audit returned warnings, errors or an incomplete report.'
    }
    $root = Split-Path -Parent $Solution
    [xml]$manifest = Get-Content -LiteralPath $Solution -Raw
    $expected = @($manifest.SelectNodes('//Project') | ForEach-Object { [IO.Path]::GetFullPath($_.Path, $root) })
    $actual = @($Report.projects | ForEach-Object { [IO.Path]::GetFullPath($_.path, $root) })
    if ($expected.Count -eq 0 -or (Compare-Object $expected $actual)) {
        throw 'NuGet audit did not cover every solution project.'
    }

    # With --vulnerable, clean projects have no package entries.
    $findings = foreach ($project in $Report.projects) {
        foreach ($framework in $project.frameworks) {
            foreach ($package in @($framework.topLevelPackages) + @($framework.transitivePackages)) {
                if ($null -ne $package) {
                    "$($package.id) $($package.resolvedVersion) $($package.vulnerabilities.advisoryurl -join ' ')"
                }
            }
        }
    }
    if ($findings) {
        $findings | Sort-Object -Unique | Write-Output
        throw 'NuGet reported vulnerable packages.'
    }
    Write-Output "NuGet audit passed for $($actual.Count) projects (direct and transitive)."
}

$solution = (Resolve-Path "$PSScriptRoot/../../AniMan.slnx").Path
$json = dotnet list $solution package --no-restore --vulnerable --include-transitive --format json --output-version 1 --source https://api.nuget.org/v3/index.json
if ($LASTEXITCODE -ne 0) { throw 'NuGet audit failed.' }
Assert-PackageReport ($json | Out-String | ConvertFrom-Json) $solution
