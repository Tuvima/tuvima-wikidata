# No live requests. Exercise the same TRX reader and Markdown output as CI.
$ErrorActionPreference = 'Stop'
$report = New-TemporaryFile
$summary = New-TemporaryFile
$previous = $env:GITHUB_STEP_SUMMARY
$env:GITHUB_STEP_SUMMARY = $summary.FullName

function Test-Report([string[]] $errors, [string[]] $expected) {
    $total = 1 + $errors.Count
    $rows = for ($i = 0; $i -lt $errors.Count; $i++) {
        $message = [System.Security.SecurityElement]::Escape($errors[$i])
        "<UnitTestResult testName='Suite.Test$i(private)' outcome='Failed'><Output><ErrorInfo><Message>$message</Message></ErrorInfo></Output></UnitTestResult>"
    }
    @"
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  <Results><UnitTestResult testName="Passing" outcome="Passed"/>$rows</Results>
  <ResultSummary><Counters total="$total" passed="1" failed="$($errors.Count)"/></ResultSummary>
</TestRun>
"@ | Set-Content $report.FullName
    Clear-Content $summary.FullName
    $outcome = if ($errors.Count) { 'failure' } else { 'success' }
    & "$PSScriptRoot/live-report.ps1" -Path $report.FullName -Outcome $outcome 6>$null
    $text = Get-Content $summary.FullName -Raw
    foreach ($part in $expected) {
        if (!$text.Contains($part)) { throw "Missing '$part' in $text" }
    }
    if ($text.Contains('private')) { throw 'Leaked test data.' }
}

try {
    $prefix = 'Tuvima.Wikidata.WikidataProviderException : '
    $lag = $prefix + 'The provider rejected query.search: maxlag.'
    Test-Report @() @('checks: Passed', '1 passed, 0 failed')
    Test-Report @(
        $lag
        'Bridge lookup failed (RateLimited): The provider rejected wbgetentities: maxlag.'
        ($prefix + 'The provider returned HTTP 503 (ServiceUnavailable) for www.wikidata.org.')
        ($prefix + 'The provider returned HTTP 429 (TooManyRequests) for www.wikidata.org.')
    ) @('checks: Provider errors only', 'Replication lag: 2', 'HTTP 503: 1', 'HTTP 429: 1')
    $network = $prefix + 'The provider request to www.wikidata.org failed after retries were exhausted.'
    Test-Report @(($network + [Environment]::NewLine + '---- System.TimeoutException : private')) @(
        'checks: Inconclusive network failures', 'Suite.Test0')
    Test-Report @(
        $lag
        "Assert.Equal() Failure: private $lag"
        ($prefix + 'The provider returned HTTP 400 (BadRequest) for www.wikidata.org.')
        'Bridge lookup failed (MalformedResponse): private'
        $network
        'Unknown failure'
    ) @('checks: Possible regression', 'unexpected errors (4)', 'Suite.Test1', 'Suite.Test5',
        'uncertain cause (1)', 'Explicit provider errors (1)', 'Replication lag: 1')

    foreach ($content in '<broken', '<TestRun/>', '<TestRun><Results><UnitTestResult outcome="NotExecuted"/></Results></TestRun>') {
        Set-Content $report.FullName $content
        try {
            & "$PSScriptRoot/live-report.ps1" -Path $report.FullName -Outcome failure
            throw 'Incomplete report accepted.'
        } catch {
            if ($_.Exception.Message -ne 'Missing, incomplete or inconsistent live test results.') { throw }
        }
    }
} finally {
    $env:GITHUB_STEP_SUMMARY = $previous
    Remove-Item -LiteralPath $report.FullName, $summary.FullName
}
