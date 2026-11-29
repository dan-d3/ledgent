<#
.SYNOPSIS
    End-to-end smoke test for the Ledgent L1 MCP server.

.DESCRIPTION
    Drives the server over stdio the way a real MCP client does — writing requests and
    reading responses while the pipe stays open — and checks the behaviour that matters:

      * a clean fact is accepted as 'proposed'
      * a first-person preference is downgraded to 'personal' (R3), and said to be
      * a credential is refused outright (R1), with no excerpt and with a hint
      * the brief cites the accepted fact, marks it unreviewed, and respects its budget
      * a retracted entry disappears from later briefs
      * a second principal cannot see the first one's personal entries (invariant I1)

    Run after 'dotnet build'. Uses a throwaway store, so it never touches your real one.

.PARAMETER Configuration
    Build configuration to run. Defaults to Debug.

.PARAMETER NoBuild
    Skip the build and run whatever is already in bin/.
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Debug',
    [switch]$NoBuild
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $repo "src\Ledgent.Server\bin\$Configuration\net10.0\Ledgent.Server.exe"

# Build by default. 'dotnet test' does not rebuild the server, because the test project
# does not reference it — so running this against a stale exe silently tests old code,
# which has already cost one debugging detour.
if (-not $NoBuild) {
    Write-Host 'Building...'
    & dotnet build (Join-Path $repo 'Ledgent.slnx') -c $Configuration -v q --nologo
    if ($LASTEXITCODE -ne 0) { throw 'build failed' }
}

if (-not (Test-Path $exe)) {
    throw "Server not built at $exe. Run: dotnet build"
}

$store = Join-Path ([System.IO.Path]::GetTempPath()) "ledgent-smoke-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $store -Force | Out-Null

$remote = 'git@github.com:Acme/Billing.git'
$requests = @(
    '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"ledgent-smoke","version":"1"}}}'
    '{"jsonrpc":"2.0","method":"notifications/initialized"}'
    '{"jsonrpc":"2.0","id":2,"method":"tools/list"}'
    ('{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"ledgent_propose","arguments":{"project":"' + $remote + '","title":"Migrations need Shared built first","body":"Running dotnet ef migrations add against Billing.csproj without building Shared first gives a misleading No DbContext found error.","kind":"pitfall","confidence":"observed","tags":["csproj","ef-core"],"paths":["src/Billing/Billing.csproj"]}}}')
    ('{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"ledgent_propose","arguments":{"project":"' + $remote + '","title":"Test runner preference","body":"I prefer running the test watcher in a split pane.","kind":"convention","confidence":"observed"}}}')
    ('{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"ledgent_propose","arguments":{"project":"' + $remote + '","title":"Release credentials","body":"The publish step authenticates with ghp_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA.","kind":"convention","confidence":"observed"}}}')
    ('{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"ledgent_brief","arguments":{"project":"https://github.com/acme/billing","tokenBudget":1200,"taskHint":"ef-core migrations"}}}')
    ('{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"ledgent_propose","arguments":{"project":"' + $remote + '","title":"Nonsense convention","body":"The billing build requires a full moon to succeed.","kind":"convention","confidence":"inferred"}}}')
    ('{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"ledgent_retract","arguments":{"project":"' + $remote + '","id":"__JUNK_ID__","reason":"I made this up; it is not true."}}}')
    ('{"jsonrpc":"2.0","id":9,"method":"tools/call","params":{"name":"ledgent_brief","arguments":{"project":"' + $remote + '","tokenBudget":1200}}}')
)
$expectedResponses = 9

$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = $exe
$psi.RedirectStandardInput = $true
$psi.RedirectStandardOutput = $true
$psi.RedirectStandardError = $true
$psi.UseShellExecute = $false
$psi.StandardOutputEncoding = [System.Text.UTF8Encoding]::new($false)
$psi.EnvironmentVariables['LEDGENT_HOME'] = $store
$psi.EnvironmentVariables['LEDGENT_PRINCIPAL_ID'] = 'local:smoke'
$psi.EnvironmentVariables['LEDGENT_PRINCIPAL_DISPLAY'] = 'Smoke Tester'

$proc = [System.Diagnostics.Process]::Start($psi)
$responses = @{}

try {
    # One request at a time, waiting for its response before sending the next.
    #
    # This matters: the server handles tool calls CONCURRENTLY. Writing every request up
    # front and then reading got responses back out of order, with the brief answered
    # before the propose that should have populated it — which looked like a server bug
    # and was a test bug. A client that needs ordering must impose it.
    foreach ($line in $requests) {
        # The retract call needs the id of the entry created two requests earlier, which
        # is only knowable at run time.
        if ($line -match '__JUNK_ID__') {
            $junkId = ($responses[7].result.content[0].text | ConvertFrom-Json).id
            $line = $line.Replace('__JUNK_ID__', $junkId)
        }

        $proc.StandardInput.WriteLine($line)
        $proc.StandardInput.Flush()

        $id = ($line | ConvertFrom-Json).id
        if ($null -eq $id) { continue }   # a notification draws no response

        while (-not $responses.ContainsKey([int]$id)) {
            $out = $proc.StandardOutput.ReadLine()
            if ($null -eq $out) { break }
            if ($out.Trim().Length -eq 0) { continue }
            $parsed = $out | ConvertFrom-Json
            if ($null -ne $parsed.id) { $responses[[int]$parsed.id] = $parsed }
        }
    }
}
finally {
    if (-not $proc.HasExited) {
        $proc.StandardInput.Close()
        $null = $proc.WaitForExit(5000)
    }
    if (-not $proc.HasExited) { $proc.Kill() }
}

function Get-ToolPayload($response) {
    if ($null -eq $response) { throw 'no response' }
    return $response.result.content[0].text | ConvertFrom-Json
}

$failures = @()
function Assert-That($condition, $message) {
    if ($condition) {
        Write-Host "  PASS  $message"
    }
    else {
        Write-Host "  FAIL  $message" -ForegroundColor Red
        $script:failures += $message
    }
}

Write-Host "Ledgent smoke test"
Write-Host "  store: $store"
Write-Host ''

Assert-That ($responses.Count -eq $expectedResponses) "received $expectedResponses responses (got $($responses.Count))"
Assert-That ($responses[1].result.serverInfo.name -eq 'ledgent') 'initialize reports serverInfo.name = ledgent'

$tools = $responses[2].result.tools | ForEach-Object { $_.name } | Sort-Object
Assert-That ($tools.Count -eq 7) "exactly 7 tools exposed at L1 (got $($tools.Count): $($tools -join ', '))"
Assert-That (-not ($tools -contains 'ledgent_promote')) 'promote is absent (requires L2)'
Assert-That (-not ($tools -match 'canon')) 'no tool writes canon (invariant I2)'

$clean = Get-ToolPayload $responses[3]
Assert-That ($clean.ok -eq $true -and $clean.scope -eq 'proposed') 'clean fact is accepted as proposed'
Assert-That ($null -ne $clean.expires_at) 'pitfall carries an expiry'

$personal = Get-ToolPayload $responses[4]
Assert-That ($personal.ok -eq $true) 'downgraded write still reports ok (caller must not retry)'
Assert-That ($personal.scope -eq 'personal') 'first-person phrasing is downgraded to personal (R3)'
Assert-That ($personal.downgraded -eq $true -and $personal.note -match 'not shared') 'response says it was not shared'

$blocked = Get-ToolPayload $responses[5]
Assert-That ($blocked.ok -eq $false -and $blocked.code -eq 'classification_blocked') 'a credential is refused (R1)'
Assert-That ($blocked.rules.rule_id -contains 'R1.github-token') 'refusal names the rule'
Assert-That ($blocked.hint -match 'never the value') 'refusal suggests what to do instead'
Assert-That (-not ($blocked.rules.excerpt)) 'refusal carries no excerpt of the secret (5.3)'

$brief = Get-ToolPayload $responses[6]
Assert-That ($brief.ok -eq $true) 'brief returns'
Assert-That ($brief.markdown -match 'Pitfalls') 'brief has a Pitfalls section'
Assert-That ($brief.markdown -match 'unreviewed') 'proposed entries are marked unreviewed (8.4)'
Assert-That ($brief.markdown -match 'unverified: Smoke Tester') 'L1 authorship is marked unverified (8.4)'
Assert-That ($brief.entry_ids -contains $clean.id) 'brief cites the accepted fact'
Assert-That ($brief.entry_ids -contains $personal.id) 'author sees their OWN personal entry (8.1)'
Assert-That ($brief.tokens_estimated -le 1200) "brief respects its budget ($($brief.tokens_estimated) <= 1200)"

$shortIds = [regex]::Matches($brief.markdown, '\[([0-9A-Z]{6})\]') | ForEach-Object { $_.Groups[1].Value }
Assert-That (($shortIds | Select-Object -Unique).Count -eq $shortIds.Count) `
    "cited short ids are distinct ($($shortIds -join ', '))"

Write-Host ''
Write-Host '--- brief, as the author ---'
Write-Host $brief.markdown

# Retraction: withdrawing a bad entry without having to invent a replacement fact.
$junk = Get-ToolPayload $responses[7]
$retracted = Get-ToolPayload $responses[8]
$afterBrief = Get-ToolPayload $responses[9]

Assert-That ($junk.scope -eq 'proposed') 'junk entry was accepted first'
Assert-That ($brief.entry_ids -notcontains $junk.id) 'junk entry postdates the earlier brief'
Assert-That ($retracted.ok -eq $true -and $null -ne $retracted.retracted_at) 'retract succeeds'
Assert-That ($afterBrief.entry_ids -notcontains $junk.id) 'retracted entry is gone from briefs'
Assert-That ($afterBrief.markdown -notmatch 'full moon') 'retracted text is gone from briefs'
Assert-That ($afterBrief.entry_ids -contains $clean.id) 'retraction did not disturb other entries'

# Invariant I1, end to end: a DIFFERENT principal against the SAME store must not see
# the personal entry, while still seeing the shared one. This is the check that matters
# most, and it cannot be made within a single session.
Write-Host '--- second principal, same store ---'
$otherRequests = @(
    '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"ledgent-smoke","version":"1"}}}'
    '{"jsonrpc":"2.0","method":"notifications/initialized"}'
    '{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"ledgent_brief","arguments":{"project":"git:github.com/acme/billing","tokenBudget":1200}}}'
    '{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"ledgent_search","arguments":{"project":"git:github.com/acme/billing","query":"split pane"}}}'
)

$psi2 = New-Object System.Diagnostics.ProcessStartInfo
$psi2.FileName = $exe
$psi2.RedirectStandardInput = $true
$psi2.RedirectStandardOutput = $true
$psi2.RedirectStandardError = $true
$psi2.UseShellExecute = $false
$psi2.StandardOutputEncoding = [System.Text.UTF8Encoding]::new($false)
$psi2.EnvironmentVariables['LEDGENT_HOME'] = $store
$psi2.EnvironmentVariables['LEDGENT_PRINCIPAL_ID'] = 'local:other'
$psi2.EnvironmentVariables['LEDGENT_PRINCIPAL_DISPLAY'] = 'Other Dev'

$proc2 = [System.Diagnostics.Process]::Start($psi2)
$otherResponses = @{}
try {
    foreach ($line in $otherRequests) {
        $proc2.StandardInput.WriteLine($line)
        $proc2.StandardInput.Flush()
        $id = ($line | ConvertFrom-Json).id
        if ($null -eq $id) { continue }
        while (-not $otherResponses.ContainsKey([int]$id)) {
            $out = $proc2.StandardOutput.ReadLine()
            if ($null -eq $out) { break }
            if ($out.Trim().Length -eq 0) { continue }
            $parsed = $out | ConvertFrom-Json
            if ($null -ne $parsed.id) { $otherResponses[[int]$parsed.id] = $parsed }
        }
    }
}
finally {
    if (-not $proc2.HasExited) {
        $proc2.StandardInput.Close()
        $null = $proc2.WaitForExit(5000)
    }
    if (-not $proc2.HasExited) { $proc2.Kill() }
}

$otherBrief = Get-ToolPayload $otherResponses[2]
$otherSearch = Get-ToolPayload $otherResponses[3]

Assert-That ($otherBrief.entry_ids -contains $clean.id) 'other principal sees the shared fact'
Assert-That (-not ($otherBrief.entry_ids -contains $personal.id)) `
    'other principal does NOT see the personal entry (invariant I1)'
Assert-That ($otherBrief.markdown -notmatch 'split pane') 'personal text is absent from their brief'
Assert-That ($otherSearch.entries.Count -eq 0) 'personal entry is unreachable by search (invariant I1)'

Write-Host $otherBrief.markdown

Remove-Item $store -Recurse -Force -ErrorAction SilentlyContinue

if ($failures.Count -gt 0) {
    Write-Host ''
    Write-Host "$($failures.Count) check(s) failed." -ForegroundColor Red
    exit 1
}

Write-Host ''
Write-Host 'All checks passed.' -ForegroundColor Green
