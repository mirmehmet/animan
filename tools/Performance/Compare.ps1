#Requires -Version 7.2
param(
    [Parameter(Mandatory)][string]$Directory,
    [string]$Baseline = "$PSScriptRoot/baseline.csv"
)
$ErrorActionPreference = 'Stop'
$old = @{}
foreach ($row in (Import-Csv -LiteralPath $Baseline)) {
    $old["$($row.Size)/$($row.Operation)/$($row.Pass)"] = $row
}
function Read-Metric([string]$value) {
    [double]::Parse($value, [Globalization.NumberStyles]::Float, [cultureinfo]::InvariantCulture)
}
foreach ($row in (Import-Csv -LiteralPath "$Directory/medians.csv")) {
    $key = "$($row.Size)/$($row.Operation)/$($row.Pass)"
    $before = $old[$key]
    if (!$before) { throw "No baseline for $key" }
    $ms = Read-Metric $row.ElapsedMs
    $base = Read-Metric $before.ElapsedMs
    [pscustomobject]@{
        Scenario = $key
        BaselineMs = $base
        CurrentMs = $ms
        ChangePct = if ($base -gt 0) { [math]::Round(100 * ($ms / $base - 1), 1) }
        CpuDeltaMs = [math]::Round((Read-Metric $row.CpuMs) - (Read-Metric $before.CpuMs), 2)
        WorkingDeltaMiB = [math]::Round((Read-Metric $row.WorkingMiB) - (Read-Metric $before.WorkingMiB), 1)
        PeakDeltaMiB = [math]::Round((Read-Metric $row.PeakMiB) - (Read-Metric $before.PeakMiB), 1)
    }
}
