param([string] $ResultsDirectory = 'TestResults')

$ErrorActionPreference = 'Stop'

# Required xUnit methods and minimum distinct cases. A renamed or removed test
# must be reviewed here, even when the remaining suite is green.
$required = [ordered]@{
    'Library migrations (v0.2.5 to v0.5.1)' = @{
        'Integration.MigrationTests.Migrate_FromV025LibraryDatabase_PreservesItemsDeduplicatesNotesAndEnforcesConstraints' = 1
        'Integration.MigrationTests.Migrate_FromV026LibraryDatabase_AddsExtendedSnapshotColumnsWithoutTouchingUserData' = 1
        'Integration.MigrationTests.Migrate_FromV040LibraryDatabase_AddsListIndexAndKeepsTheStatusGuard' = 1
        'Integration.LibraryV051Tests.Migrate_OpensV051LibraryWithPreferences' = 1
    }
    'Portable backups (v1, v2 and v0.5.1)' = @{
        'Services.ExportServiceTests.Import_FrozenV1Backup_RestoresEveryUserFieldAndMarksSnapshotsLegacy' = 1
        'Services.ExportServiceTests.Import_FrozenV2Backup_RestoresEveryField' = 1
        'Integration.LibraryV051Tests.Import_ReadsV051PortableBackupOffline' = 1
        'Integration.LibraryV051Tests.RepeatedImports_PreserveEveryPortableField' = 2
    }
    'Large library (1,001 titles) and backup (>50 MiB)' = @{
        'Services.LargeBackupTests.LargeLibrary_RoundTripRestoresEveryTitleWithItsNotesAndProgress' = 1
        'Services.LargeBackupTests.Import_RealFileOverOld50MbLimit_StreamsAndRestoresSuccessfully' = 1
    }
    'Migration failure and recovery' = @{
        'Integration.LibraryMigrationBackupTests.BlockedBackupDirectory_StopsBeforeMigration' = 1
        'Integration.LibraryMigrationBackupTests.FailedWrite_DiscardsTemporaryCopyAndKeepsVerifiedBackup' = 3
        'Integration.LibraryMigrationBackupTests.FailedMigration_RestoresEveryFieldInSeparateDatabase' = 2
        'Integration.LibraryMigrationBackupTests.InvalidCopy_DoesNotReplaceAnyOfTheThreeVerifiedBackups' = 1
    }
    'Failed and cancelled writes' = @{
        'Integration.ImportAtomicityTests.Overwrite_WhenRecoveryDirectoryIsBlocked_LeavesLibraryUntouched' = 1
        'Integration.ImportAtomicityTests.Import_Overwrite_FailingInsert_PreservesAllLinkedDataAndCovers' = 1
        'Integration.ImportAtomicityTests.Import_Overwrite_CancelledDuringSave_RollsBackAndPreservesAllLinkedDataAndCovers' = 1
        'Services.LargeBackupTests.BatchedImport_PreservesSingleTransactionAtomicityWhenLaterBatchFails' = 1
        'Services.LargeBackupTests.Export_VerificationFailure_PreservesPreviousGoodExportAndCleansTempFiles' = 1
        'Services.LargeBackupTests.Export_CancelledMidWrite_PreservesPreviousGoodExportAndCleansTempFiles' = 1
    }
}

$issues = [Collections.Generic.List[string]]::new()
$reports = if (Test-Path -LiteralPath $ResultsDirectory -PathType Container) {
    Get-ChildItem -LiteralPath $ResultsDirectory -Filter '*.trx' -File -Recurse
}
if (!$reports) {
    if ($env:GITHUB_STEP_SUMMARY) { '### Failed to find test reports' | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY }
    throw "No TRX reports found in $ResultsDirectory"
}
$results = foreach ($file in $reports) {
    [xml]$report = Get-Content -LiteralPath $file.FullName -Raw
    $run = $report.TestRun
    $cases = @($run.Results.UnitTestResult | Where-Object { $_.testName })
    if (!$cases.Count -or $cases.Count -ne [int]$run.ResultSummary.Counters.total -or
        $run.ResultSummary.outcome -notin 'Completed', 'Passed') {
        $issues.Add("Incomplete or failed report ($($file.Name))")
    }
    $cases
}

$all = @($results)
foreach ($project in 'AniMan.Tests', 'AniMan.ViewModelTests') {
    if (!($all.testName -like "$project.*")) { $issues.Add("Missing results for $project") }
}
$passed = @($all | Where-Object outcome -eq Passed).Count
$skipped = @($all | Where-Object outcome -eq NotExecuted).Count
$failed = $all.Count - $passed - $skipped
if ($failed) { $issues.Add("$failed tests did not complete successfully") }

$byMethod = ($all | Group-Object { $_.testName.Split('(')[0] } -AsHashTable -AsString) ?? @{}
$summary = @(
    "### Tests: $passed passed, $failed failed, $skipped skipped (of $($all.Count))"
    ''
    '| Required data checks | Passed | Status |'
    '| --- | ---: | --- |'
    foreach ($group in $required.Keys) {
        $before = $issues.Count
        $successes = 0
        foreach ($method in $required[$group].Keys) {
            $matchesForMethod = $byMethod["AniMan.Tests.$method"]
            $distinct = @($matchesForMethod | Where-Object outcome -eq Passed | Sort-Object testName -Unique)
            $successes += $distinct.Count
            if ($distinct.Count -lt $required[$group][$method] -or $distinct.Count -ne $matchesForMethod.Count) {
                $issues.Add("Missing, duplicate, skipped or failed case in $method")
            }
        }
        $status = if ($before -eq $issues.Count) { 'Passed' } else { 'FAILED' }
        "| $group | $successes | $status |"
    }
    ''
    foreach ($issue in $issues) { "- $issue" }
)
$summary
if ($env:GITHUB_STEP_SUMMARY) { $summary | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY }
if ($issues.Count) { throw 'Test results did not pass the required checks.' }
