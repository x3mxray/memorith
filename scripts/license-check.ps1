<#
.SYNOPSIS
  NuGet license guardrail (ADR-0008). Scans every package, including transitive ones, of a solution
  or project and fails on a license that is not allowed or on a blocked package version.

.DESCRIPTION
  Policy lives in build/license-allowlist.json:
    allowedLicenses   SPDX identifiers that are allowed.
    packageOverrides  per-package (id + exact version) license for packages whose metadata is missing
                      or only a license URL; each entry carries a reason.
    blockedPackages   package ids (wildcards allowed) that are blocked from a minimum version up,
                      whatever license they report.
  The scan uses the nuget-license dotnet tool (Apache-2.0), pinned in .config/dotnet-tools.json.
  nuget-license reads obj/project.assets.json, so the input is restored first unless -NoRestore is set.

  Exit codes: 0 = clean, 1 = license or blocklist violation, 2 = the scan itself failed.

.EXAMPLE
  ./scripts/license-check.ps1
  ./scripts/license-check.ps1 -Path build/license-fixture/LicenseFixture.csproj   # must fail
#>
[CmdletBinding()]
param(
    # Solution or project to scan, relative to the repository root or absolute.
    [string] $Path = 'Memorith.slnx',
    # Policy file.
    [string] $Policy = 'build/license-allowlist.json',
    # Optional file for the full nuget-license JSON report (all packages with their licenses).
    [string] $ReportPath,
    # Skip 'dotnet tool restore' and 'dotnet restore' (CI restores in an earlier step).
    [switch] $NoRestore
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repoRoot = Split-Path -Parent $PSScriptRoot
$work = $null
Push-Location $repoRoot
try {
    $inputPath = (Resolve-Path $Path).Path
    $policyData = Get-Content -Raw (Resolve-Path $Policy).Path | ConvertFrom-Json

    $work = Join-Path ([IO.Path]::GetTempPath()) ("memorith-license-" + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $work | Out-Null
    $utf8 = New-Object System.Text.UTF8Encoding($false)

    function Write-JsonFile([string] $file, $value) {
        [IO.File]::WriteAllText($file, (ConvertTo-Json -InputObject $value -Depth 5), $utf8)
    }

    # nuget-license takes the allow-list and the overrides as separate JSON files.
    $allowedFile = Join-Path $work 'allowed.json'
    Write-JsonFile $allowedFile @($policyData.allowedLicenses)

    $overrideFile = Join-Path $work 'overrides.json'
    $overrides = @($policyData.packageOverrides | ForEach-Object {
        [ordered]@{ Id = $_.id; Version = $_.version; License = $_.license }
    })
    Write-JsonFile $overrideFile $overrides

    $reportFile = if ($ReportPath) { [IO.Path]::GetFullPath((Join-Path $repoRoot $ReportPath)) } else { Join-Path $work 'report.json' }

    if (-not $NoRestore) {
        dotnet tool restore | Out-Host
        if ($LASTEXITCODE -ne 0) { Write-Error 'dotnet tool restore failed'; exit 2 }
        dotnet restore $inputPath | Out-Host
        if ($LASTEXITCODE -ne 0) { Write-Host "dotnet restore failed for $inputPath"; exit 2 }
    }

    Write-Host "Scanning $inputPath (transitive) against $Policy"
    dotnet tool run nuget-license -i $inputPath -t -a $allowedFile -override $overrideFile -o JsonPretty -fo $reportFile | Out-Host
    $toolExit = $LASTEXITCODE

    if (-not (Test-Path $reportFile)) {
        Write-Host "nuget-license produced no report (exit code $toolExit)."
        exit 2
    }
    # Windows PowerShell 5.1 returns a JSON array as one object; piping through ForEach-Object unrolls it.
    $packages = @(Get-Content -Raw $reportFile | ConvertFrom-Json | ForEach-Object { $_ })
    if ($packages.Count -eq 0) { Write-Host 'nuget-license reported no packages.'; exit 2 }

    $violations = New-Object System.Collections.Generic.List[string]

    foreach ($pkg in $packages) {
        $errProp = $pkg.PSObject.Properties['ValidationErrors']
        if ($null -eq $errProp) { continue }
        foreach ($err in @($errProp.Value)) {
            if ($null -ne $err) {
                $licProp = $pkg.PSObject.Properties['License']
                $license = if ($licProp -and $licProp.Value) { $licProp.Value } else { '<none>' }
                $violations.Add(("LICENSE   {0} {1}: {2} (license: {3})" -f $pkg.PackageId, $pkg.PackageVersion, $err.Error, $license))
            }
        }
    }

    function ConvertTo-NumericVersion([string] $v) {
        $core = ($v -split '[-+]')[0]
        $parts = @($core -split '\.')
        while ($parts.Count -lt 3) { $parts += '0' }
        $last = [Math]::Min(3, $parts.Count - 1)
        return [version]($parts[0..$last] -join '.')
    }

    foreach ($pkg in $packages) {
        foreach ($rule in @($policyData.blockedPackages)) {
            if ($pkg.PackageId -like $rule.id) {
                # A pre-release of the blocked version counts as blocked.
                if ((ConvertTo-NumericVersion $pkg.PackageVersion) -ge (ConvertTo-NumericVersion $rule.minVersion)) {
                    $violations.Add(("BLOCKED   {0} {1}: {2} >= {3} is not allowed ({4})" -f $pkg.PackageId, $pkg.PackageVersion, $rule.id, $rule.minVersion, $rule.reason))
                }
            }
        }
    }

    if ($violations.Count -gt 0) {
        Write-Host ""
        Write-Host ("License check FAILED: {0} violation(s) in {1} package(s) scanned." -f $violations.Count, $packages.Count)
        $violations | Sort-Object -Unique | ForEach-Object { Write-Host "  $_" }
        Write-Host "Policy: $Policy (ADR-0008). Fix the dependency, or add a reviewed override with a reason."
        exit 1
    }

    if ($toolExit -ne 0) {
        Write-Host "nuget-license exited with $toolExit but reported no validation errors; treating as a scan failure."
        exit 2
    }

    Write-Host ("License check passed: {0} package(s) scanned, all allowed." -f $packages.Count)
    exit 0
}
catch {
    Write-Host "License scan failed: $_"
    exit 2
}
finally {
    Pop-Location
    if ($work -and (Test-Path $work)) { Remove-Item -Recurse -Force $work }
}
