param([Parameter(Mandatory)][string]$Directory)
$ErrorActionPreference = 'Stop'
$rows = Import-Csv "$Directory/samples.csv"
$info = Get-Content -Raw "$Directory/environment.json" | ConvertFrom-Json
function Get-MedianValue($values) {
    $sorted = @($values | ForEach-Object { [double]::Parse($_, [cultureinfo]::InvariantCulture) } | Sort-Object)
    $half = [math]::Floor($sorted.Count / 2)
    $median = if ($sorted.Count % 2) { $sorted[$half] } else { ($sorted[$half-1] + $sorted[$half]) / 2 }
    return $median.ToString('0.###', [cultureinfo]::InvariantCulture)
}
$groups = $rows | Group-Object Size,Operation,Pass
$perTrial = if ($info.UiOnly) { 16 } else { 23 }
if ($groups.Count -ne $perTrial * $info.Sizes.Count) { throw 'Missing scenarios' }
$groups | ForEach-Object {
    $items = $_.Group
    if (($items.Trial | Sort-Object -Unique).Count -ne $info.Trials -or $items.Count -ne $info.Trials) {
        throw "Trial mismatch $($_.Name)"
    }
    [pscustomobject]@{
        Size = $items[0].Size
        Operation = $items[0].Operation
        Pass = $items[0].Pass
        ElapsedMs = Get-MedianValue $items.ElapsedMs
        CpuMs = Get-MedianValue $items.CpuMs
        WorkingMiB = Get-MedianValue $items.WorkingMiB
        PeakMiB = Get-MedianValue $items.PeakMiB
    }
} | Export-Csv "$Directory/medians.csv"
