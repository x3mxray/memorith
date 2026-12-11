<#
.SYNOPSIS
    Resets the Skywings demo between rehearsals: erases the demo visitors in Memorith (T4d.10).

.DESCRIPTION
    Erases guests through the GDPR erasure API (POST /v1/guests/{guestRef}/erase, T5.1) and waits until
    every erasure has completed. An erasure deletes the guest's facts, signals, profile, consents,
    identity links and cached rankings, including those of the devices merged into it, and clears the
    memory* traits in CDP (a MEMORITH_TRAITS event with every key empty for each of its browser ids).

    Which guests:
      -BrowserId / -Identity  the visitors named (a browser id, or kind=value for a site login,
                              for example email=anna@example.com or membershipId=12345678);
      -AllGuests              every active, non-synthetic guest of the tenant, read from the local
                              AppHost's Postgres container (read-only; needs Docker). Add -SeenSince
                              to keep guests not seen since then. Personas (synthetic guests) are kept.

    What it does not do, because the embedded CDP has no API for it:
      - delete CDP profiles: start every tab with SE Inspect's "New visitor" for a fresh browser id;
      - delete Page builder variants an agent created in act 6: the script reminds you to do it by hand.

    The API key needs the scope guests:erase (the travel tenant's "demo-reset" key). It is read from
    $env:MEMORITH_RESET_API_KEY, or prompted for; never pass it as an argument.

.EXAMPLE
    scripts/demo-reset.ps1 -AllGuests -WhatIf
    Lists how many guests would be erased, and erases nothing.

.EXAMPLE
    scripts/demo-reset.ps1 -AllGuests -SeenSince (Get-Date).AddHours(-3)
    Erases every visitor seen in the last three hours, after a confirmation (-Confirm:$false skips it).

.EXAMPLE
    scripts/demo-reset.ps1 -Identity 'email=anna@example.com' -BrowserId 4a1f...
    Erases Anna (and every device merged into her) and one other visitor.
#>
[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'High')]
param(
    [string[]] $BrowserId = @(),
    [string[]] $Identity = @(),
    [switch] $AllGuests,
    [Nullable[datetime]] $SeenSince = $null,
    [string] $Tenant = 'travel',
    [string] $ApiUrl = 'http://localhost:5125',
    [int] $TimeoutSeconds = 120
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Format-Ref([string] $value) {
    if ($value.Length -le 12) { return $value }
    return $value.Substring(0, 6) + '...' + $value.Substring($value.Length - 4)
}

function Get-DemoGuests([string] $tenant, [Nullable[datetime]] $since) {
    if ($tenant -notmatch '^[A-Za-z0-9_-]+$') { throw "Tenant name '$tenant' is not a plain name." }

    $container = docker ps --filter 'volume=memorith-postgres-data' --format '{{.Names}}' | Select-Object -First 1
    if (-not $container) {
        throw "No running Postgres container with the volume memorith-postgres-data. Start the AppHost first."
    }

    $sinceFilter = ''
    if ($since) {
        $iso = ([datetime] $since).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
        $sinceFilter = "and greatest(g.last_seen_at, (select max(m.last_seen_at) from guest m where m.merged_into = g.id)) >= timestamptz '$iso'"
    }

    # One reference per guest that holds data (a merge target, or a guest never merged): a browser id if it
    # has one, else its newest site login. A reference of a merged device resolves to its target.
    $sql = @"
select coalesce(l.kind || '|' || l.value, '-')
from guest g
join tenant t on t.id = g.tenant_id
left join lateral (
    select il.kind, il.value
    from identity_link il
    where il.tenant_id = g.tenant_id
      and (il.guest_id = g.id or il.guest_id in (select m.id from guest m where m.merged_into = g.id))
    order by (il.kind = 'browser_id') desc, il.created_at desc
    limit 1) l on true
where t.name = '$tenant'
  and g.status = 'active'
  and g.merged_into is null
  and not g.is_synthetic
  $sinceFilter
order by g.last_seen_at;
"@

    # The password stays inside the container: psql reads the container's own POSTGRES_PASSWORD.
    $rows = $sql | docker exec -i $container sh -c 'PGPASSWORD=$POSTGRES_PASSWORD psql -U ${POSTGRES_USER:-postgres} -d memorith -At -v ON_ERROR_STOP=1'
    if ($LASTEXITCODE -ne 0) { throw "The guest query failed in container $container (exit $LASTEXITCODE)." }

    $guests = @()
    $noRef = 0
    foreach ($row in @($rows)) {
        if (-not $row) { continue }
        if ($row -eq '-') { $noRef++; continue }
        $parts = $row.Split('|', 2)
        $guests += [pscustomobject]@{ Kind = $parts[0]; Value = $parts[1] }
    }

    if ($noRef -gt 0) { Write-Warning "$noRef guest(s) have no identity link and can't be erased through the API; erase them in Admin." }
    return , $guests
}

function Invoke-Memorith([System.Net.Http.HttpClient] $client, [string] $method, [string] $path) {
    $request = New-Object System.Net.Http.HttpRequestMessage ([System.Net.Http.HttpMethod]::new($method)), $path
    $response = $client.SendAsync($request).GetAwaiter().GetResult()
    $text = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    $body = $null
    if ($text -and $text.TrimStart().StartsWith('{')) { $body = $text | ConvertFrom-Json }
    return [pscustomobject]@{ Status = [int] $response.StatusCode; Body = $body }
}

# --- Targets ---------------------------------------------------------------------------------------------

$targets = @()
foreach ($id in $BrowserId) {
    if ($id) { $targets += [pscustomobject]@{ Kind = 'browser_id'; Value = $id.Trim() } }
}
foreach ($pair in $Identity) {
    $parts = $pair.Split('=', 2)
    if ($parts.Count -ne 2 -or -not $parts[0].Trim() -or -not $parts[1].Trim()) {
        throw "-Identity '$pair' must be kind=value, for example email=anna@example.com."
    }
    $targets += [pscustomobject]@{ Kind = $parts[0].Trim(); Value = $parts[1].Trim() }
}
if ($AllGuests -or $SeenSince) {
    $targets += Get-DemoGuests $Tenant $SeenSince
}
elseif ($targets.Count -eq 0) {
    throw 'Name the guests to erase: -BrowserId, -Identity kind=value, or -AllGuests [-SeenSince <time>].'
}

$seen = @{}
$targets = @($targets | Where-Object { $key = "$($_.Kind)|$($_.Value)"; if ($seen.ContainsKey($key)) { $false } else { $seen[$key] = $true; $true } })

$scope = if ($SeenSince) { " seen since $(([datetime] $SeenSince).ToString('yyyy-MM-dd HH:mm'))" } else { '' }
Write-Host "Tenant $Tenant at $ApiUrl : $($targets.Count) guest(s) to erase$scope."
if ($targets.Count -eq 0) {
    Write-Host 'Nothing to erase.'
    exit 0
}

if (-not $PSCmdlet.ShouldProcess("$($targets.Count) guest(s) of tenant $Tenant at $ApiUrl", 'Erase (GDPR erasure, cannot be undone)')) {
    exit 0
}

# --- Erase -----------------------------------------------------------------------------------------------

$apiKey = $env:MEMORITH_RESET_API_KEY
if (-not $apiKey) {
    $secure = Read-Host -AsSecureString 'Memorith API key with the scope guests:erase (or set $env:MEMORITH_RESET_API_KEY)'
    $apiKey = [System.Net.NetworkCredential]::new('', $secure).Password
}
if (-not $apiKey) { throw 'No API key.' }

Add-Type -AssemblyName System.Net.Http
$client = New-Object System.Net.Http.HttpClient
$client.BaseAddress = [Uri] ($ApiUrl.TrimEnd('/') + '/')
$client.Timeout = [TimeSpan]::FromSeconds(30)
$client.DefaultRequestHeaders.Add('X-Api-Key', $apiKey)
$client.DefaultRequestHeaders.Add('ngrok-skip-browser-warning', '1')

try {
    $health = Invoke-Memorith $client 'GET' 'health/ready'
    if ($health.Status -ne 200) { throw "Memorith at $ApiUrl is not ready (health/ready returned $($health.Status))." }

    $results = @()
    foreach ($target in $targets) {
        $path = 'v1/guests/' + [Uri]::EscapeDataString($target.Value) + '/erase?guestRefKind=' + [Uri]::EscapeDataString($target.Kind)
        $response = Invoke-Memorith $client 'POST' $path
        $result = [pscustomobject]@{
            Kind = $target.Kind; Ref = (Format-Ref $target.Value); ErasureId = $null
            Status = $null; Cdp = $null; Note = ''
        }
        switch ($response.Status) {
            202 { $result.ErasureId = $response.Body.erasureId; $result.Status = $response.Body.status; $result.Cdp = $response.Body.cdp }
            404 { $result.Status = 'not_found'; $result.Note = 'unknown or already erased' }
            { $_ -eq 401 -or $_ -eq 403 } { throw "The API key was refused ($($response.Status)). It needs the scope guests:erase in tenant $Tenant." }
            400 { $result.Status = 'error'; $result.Note = 'invalid reference (unknown kind?)' }
            default { $result.Status = 'error'; $result.Note = "HTTP $($response.Status)" }
        }
        $results += $result
    }

    # The Workers erase each guest in its partition, usually within a few seconds.
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ($true) {
        $pending = @($results | Where-Object { $_.ErasureId -and $_.Status -ne 'completed' })
        if ($pending.Count -eq 0 -or (Get-Date) -gt $deadline) { break }
        Start-Sleep -Seconds 1
        foreach ($result in $pending) {
            $response = Invoke-Memorith $client 'GET' ('v1/erasures/' + $result.ErasureId)
            if ($response.Status -eq 200) { $result.Status = $response.Body.status; $result.Cdp = $response.Body.cdp }
        }
    }
}
finally {
    $client.Dispose()
}

foreach ($result in $results) {
    if ($result.ErasureId -and $result.Status -ne 'completed') { $result.Note = "still pending after $TimeoutSeconds s" }
    elseif ($result.Cdp -eq 'failed') { $result.Note = 'Memorith erased; CDP traits not cleared' }
}
$results | Format-Table Kind, Ref, Status, Cdp, Note -AutoSize | Out-String -Width 200 | Write-Host

$erased = @($results | Where-Object { $_.Status -eq 'completed' }).Count
$failed = @($results | Where-Object { $_.Status -ne 'completed' -and $_.Status -ne 'not_found' }).Count
Write-Host "Erased $erased, not found $(@($results | Where-Object { $_.Status -eq 'not_found' }).Count), failed or pending $failed."
Write-Host ''
Write-Host 'Before the next rehearsal:'
Write-Host '  1. In every tab, open SE Inspect (?inspect=1) and click "New visitor": the CDP profiles stay (no API deletes them).'
Write-Host '  2. If act 6 ran, delete the Page builder variants the agent created (home page, Personalize), by hand.'
Write-Host '  3. Sign in with a new email for the demo login if the old CDP profile (its affinities) must not come back.'

if ($failed -gt 0) { exit 1 }
exit 0
