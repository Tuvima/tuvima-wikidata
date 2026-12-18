# Read only structured test failures. A maxlag mention in output, an assertion
# or a neighbouring test must never reclassify a different failure.
param(
    [Parameter(Mandatory)] [string] $Path,
    [Parameter(Mandatory)] [ValidateSet('success', 'failure')] [string] $Outcome
)
$ErrorActionPreference = 'Stop'

function Get-LiveFailure([string] $message) {
    # xUnit appends inner exceptions after the outer message on separate lines.
    $firstLine = ($message -split '\r?\n', 2)[0]
    if ($firstLine -notmatch '^(?:Tuvima\.Wikidata\.WikidataProviderException\s*:\s*|Bridge lookup failed \((?:RateLimited|TransientNetworkFailure)\): )(?<reason>.+)$') {
        return 'Review'
    }
    $reason = $Matches.reason
    switch -Regex ($reason) {
        '^The provider rejected [\w.+-]+: maxlag\.$' { return 'Replication lag' }
        '^The provider rejected [\w.+-]+: ratelimited\.$|^The provider requested a pause\.$' { return 'Rate limit' }
        '^The provider rejected [\w.+-]+: (readonly|internal_api_error_dbconnectionerror|internal_api_error_dbquerytimeouterror)\.$' { return 'Provider unavailable' }
        '^The provider returned HTTP (429|5\d\d) \(\w+\) for [\w.-]+\.$' { return "HTTP $($Matches[1])" }
        '^The provider request to [\w.-]+ failed after retries were exhausted\.$|^The provider returned HTTP 408 ' { return 'Transport' }
        default { return 'Review' }
    }
}

try {
    $xml = [System.Xml.XmlDocument]::new()
    $xml.XmlResolver = $null
    $xml.Load((Resolve-Path -LiteralPath $Path).Path)
    $results = @($xml.TestRun.Results.UnitTestResult | Where-Object { $_ })
    $counts = $xml.TestRun.ResultSummary.Counters
    $passed = @($results | Where-Object outcome -eq 'Passed').Count
    $failed = @($results | Where-Object outcome -eq 'Failed')
    if (!$results.Count -or $results.Count -ne $counts.total -or
        $passed -ne $counts.passed -or $failed.Count -ne $counts.failed -or
        $passed + $failed.Count -ne $results.Count -or
        ($Outcome -eq 'success') -ne ($failed.Count -eq 0)) {
        throw 'Unexpected test counts or runner status.'
    }
} catch {
    '## Live Wikimedia checks: incomplete run' >> $env:GITHUB_STEP_SUMMARY
    'Check the test runner log. No provider diagnosis is safe.' >> $env:GITHUB_STEP_SUMMARY
    throw 'Missing, incomplete or inconsistent live test results.'
}

$provider = @()
$transport = @()
$review = @()
foreach ($test in $failed) {
    # No provider payload, request URL or theory arguments in the summary.
    $name = ($test.testName -split '\(')[0] -replace '[^A-Za-z0-9_.]', '_'
    $category = Get-LiveFailure ([string]$test.Output.ErrorInfo.Message).Trim()
    switch ($category) {
        'Review'    { $review += $name }
        'Transport' { $transport += $name }
        default     { $provider += $category }
    }
}

$verdict = if ($review.Count) { 'Possible regression' }
           elseif ($transport.Count) { 'Inconclusive network failures' }
           elseif ($provider.Count) { 'Provider errors only' }
           else { 'Passed' }

$summary = @(
    "## Live Wikimedia checks: $verdict"
    "$passed passed, $($failed.Count) failed out of $($results.Count)."
    ''
    "### Possible regressions or unexpected errors ($($review.Count))"
    foreach ($name in $review) { "- $name" }
    "### Network failures with uncertain cause ($($transport.Count))"
    foreach ($name in $transport) { "- $name" }
    "### Explicit provider errors ($($provider.Count))"
    foreach ($group in ($provider | Group-Object)) { "- $($group.Name): $($group.Count)" }
    if ($failed.Count) { 'See the integration test log for details. Failed lookups do not verify application behavior.' }
)
$summary >> $env:GITHUB_STEP_SUMMARY
if ($review.Count) { Write-Host "::error::$($review.Count) unexpected live failures require investigation." }
if ($transport.Count) { Write-Host "::warning::$($transport.Count) live failures had an uncertain network cause." }
if ($provider.Count) { Write-Host "::warning::$($provider.Count) live tests received explicit provider errors." }
