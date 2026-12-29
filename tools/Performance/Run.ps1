#Requires -Version 7.2
param(
    [ValidateSet(100,500,1000,5000)][int[]]$Sizes = @(100,500,1000,5000),
    [ValidateRange(1,20)][int]$Trials = 3,
    [switch]$NoBuild,
    [switch]$UiOnly,
    [switch]$KeepFixtures
)
$ErrorActionPreference = 'Stop'
if (($Sizes | Sort-Object -Unique).Count -ne $Sizes.Count) { throw 'Duplicate scenario size' }
$repo = (Resolve-Path "$PSScriptRoot/../..").Path
$project = Join-Path $repo 'src/AniMan'
if (!$NoBuild) {
    dotnet restore "$project/AniMan.csproj" --locked-mode
    if ($LASTEXITCODE) { throw 'Restore failed' }
    dotnet build "$project/AniMan.csproj" -c Performance -p:Optimize=true --no-restore
    if ($LASTEXITCODE) { throw 'Build failed' }
}
$exe = Join-Path $project 'bin/Performance/net10.0-windows/win-x64/AniMan.exe'
$id = [guid]::NewGuid().ToString('N')
$root = Join-Path ([IO.Path]::GetTempPath()) "AniMan.Performance/$id"
$output = Join-Path $repo ".audit/performance/$id"
New-Item -ItemType Directory -Path $output | Out-Null
Write-Output "Results $output"
@{
    DateUtc = [datetime]::UtcNow.ToString('o')
    Commit = (git -C $repo rev-parse HEAD)
    SDK = (dotnet --version)
    OS = [Environment]::OSVersion.VersionString
    CPU = $env:PROCESSOR_IDENTIFIER
    Processors = [Environment]::ProcessorCount
    Trials = $Trials
    UiOnly = [bool]$UiOnly
    Sizes = $Sizes
    Binary = (Get-FileHash "$project/bin/Performance/net10.0-windows/win-x64/AniMan.dll").Hash
} | ConvertTo-Json | Set-Content "$output/environment.json"
'Size,Trial,Operation,Pass,ElapsedMs,CpuMs,WorkingMiB,PeakMiB' | Set-Content "$output/samples.csv"
'Size,Trial,Media,Pass,Decoded' | Set-Content "$output/covers.csv"

function Invoke-PerfWorker([string]$Mode, [int]$Trial) {
    $process = Start-Process -FilePath $exe -ArgumentList $id,$size,$Trial,$Mode -WindowStyle Hidden -PassThru
    if (!$process.WaitForExit(600000)) {
        $process.Kill()
        throw "Timeout $size $Trial $Mode"
    }
    if ($process.ExitCode -ne 0) {
        if (Test-Path "$root/$size/failure.txt") { Get-Content "$root/$size/failure.txt" }
        throw "Worker failed $size $Trial $Mode. Logs in $root"
    }
    if (Select-String -Path "$root/$size/logs/*.log" -Pattern '\[(ERR|FTL)\]|items need extended metadata') {
        throw "Unexpected error or background repair. Inspect $root/$size/logs"
    }
    Write-Output "$(Get-Date -Format HH:mm:ss) $size $Trial $Mode"
}

foreach ($size in $Sizes) {
    Invoke-PerfWorker seed 0
    foreach ($trial in 1..$Trials) {
        Invoke-PerfWorker ui $trial
        if (!$UiOnly) { Invoke-PerfWorker data $trial }
        $rows = @(Get-Content "$root/$size/samples.csv" | Where-Object { $_.StartsWith("$size,$trial,") })
        if ($rows.Count -ne $(if ($UiOnly) { 16 } else { 23 })) { throw 'Incomplete trial' }
        $rows | Add-Content "$output/samples.csv"
        Get-Content "$root/$size/covers.csv" | Where-Object { $_.StartsWith("$trial,") } |
            ForEach-Object { "$size,$_" } | Add-Content "$output/covers.csv"
        Copy-Item "$root/$size/display.txt" "$output/display.txt"
    }
}
& "$PSScriptRoot/Summarize.ps1" -Directory $output
if ($KeepFixtures) {
    Write-Output "Synthetic files $root"
} else {
    # Only this invocation's private temporary fixture tree. Reports live in the repo.
    $parent = Get-Item -LiteralPath (Join-Path ([IO.Path]::GetTempPath()) 'AniMan.Performance')
    $fixture = Get-Item -LiteralPath $root
    if ($parent.LinkType -or $fixture.LinkType -or $fixture.Parent.FullName -ne $parent.FullName -or
        $fixture.Name -ne $id -or $fixture.FullName -ne [IO.Path]::GetFullPath($root)) {
        throw "Unexpected fixture directory $root"
    }
    Remove-Item -LiteralPath $fixture.FullName -Recurse -Force
}
