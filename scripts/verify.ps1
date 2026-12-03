<#
.SYNOPSIS
    Imperative quality gate runner for Ching Serials.
    Shared by local developers, AI coding agents, Git hooks, and GitHub Actions CI.

.EXAMPLE
    pwsh scripts/verify.ps1 -Doctor
    pwsh scripts/verify.ps1 -Docs
    pwsh scripts/verify.ps1 -Format
    pwsh scripts/verify.ps1 -Fast
    pwsh scripts/verify.ps1 -Full
    pwsh scripts/verify.ps1 -Release -Version 1.0.0
    pwsh scripts/verify.ps1 -Milestone M1
#>
[CmdletBinding()]
param(
    [switch]$Doctor,
    [switch]$Docs,
    [switch]$Format,
    [switch]$Fast,
    [switch]$Full,
    [switch]$Release,
    [ValidateSet('', 'M0', 'M1', 'M2', 'M3', 'M4', 'M5', 'M6', 'M7', 'M8', 'M9', 'M10', 'M11')]
    [string]$Milestone = '',
    [string]$Version = '0.0.3'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$SlnPath = Join-Path $RepoRoot 'ChingSerials.sln'
$AppProj = Join-Path $RepoRoot 'src\ChingSerials.App\ChingSerials.App.csproj'
$CoreTestProj = Join-Path $RepoRoot 'tests\ChingSerials.Core.Tests\ChingSerials.Core.Tests.csproj'
$IntegrationTestProj = Join-Path $RepoRoot 'tests\ChingSerials.IntegrationTests\ChingSerials.IntegrationTests.csproj'
$McpTestProj = Join-Path $RepoRoot 'tests\ChingSerials.Mcp.Tests\ChingSerials.Mcp.Tests.csproj'
$PackagesProps = Join-Path $RepoRoot 'Directory.Packages.props'

# Default to -Fast if no mode switch was supplied
if (-not ($Doctor -or $Docs -or $Format -or $Fast -or $Full -or $Release -or $Milestone)) {
    $Fast = $true
}

$Results = [System.Collections.Generic.List[pscustomobject]]::new()
$Script:HasFailure = $false

function Invoke-GateStep {
    param(
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][scriptblock]$Action,
        [string]$Remediation = ''
    )

    Write-Host "`n==> [$Name]" -ForegroundColor Cyan
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    try {
        $outcome = & $Action
        $sw.Stop()
        if ($outcome -eq 'SKIP') {
            Write-Host "[SKIP] $Name ($($sw.Elapsed.TotalSeconds.ToString('F2'))s)" -ForegroundColor Yellow
            $Results.Add([pscustomobject]@{ Step = $Name; Status = 'SKIP'; Seconds = $sw.Elapsed.TotalSeconds.ToString('F2'); Hint = '' })
        }
        else {
            Write-Host "[PASS] $Name ($($sw.Elapsed.TotalSeconds.ToString('F2'))s)" -ForegroundColor Green
            $Results.Add([pscustomobject]@{ Step = $Name; Status = 'PASS'; Seconds = $sw.Elapsed.TotalSeconds.ToString('F2'); Hint = '' })
        }
    }
    catch {
        $sw.Stop()
        $Script:HasFailure = $true
        $msg = $_.Exception.Message
        Write-Host "[FAIL] $Name ($($sw.Elapsed.TotalSeconds.ToString('F2'))s): $msg" -ForegroundColor Red
        if ($Remediation) {
            Write-Host "       Fix: $Remediation" -ForegroundColor DarkYellow
        }
        $Results.Add([pscustomobject]@{ Step = $Name; Status = 'FAIL'; Seconds = $sw.Elapsed.TotalSeconds.ToString('F2'); Hint = $Remediation })
    }
}

function Test-DotNet11Sdk {
    $dotnetCmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if (-not $dotnetCmd) {
        return $null
    }
    $sdks = & dotnet --list-sdks 2>$null
    $sdk11 = $sdks | Where-Object { $_ -match '^11\.' } | Select-Object -Last 1
    return $sdk11
}

function Invoke-DoctorCheck {
    Invoke-GateStep -Name 'Environment: .NET 11 SDK' -Remediation 'Install .NET 11 SDK (x64) from https://dotnet.microsoft.com/download/dotnet/11.0' -Action {
        $sdk11 = Test-DotNet11Sdk
        $allSdks = (& dotnet --list-sdks 2>$null) -join ', '
        if (-not $sdk11) {
            throw ".NET 11 SDK not found. Installed SDKs: [$allSdks]"
        }
        Write-Host "Found .NET 11 SDK: $sdk11"
    }

    Invoke-GateStep -Name 'Environment: Git Hooks Path' -Remediation 'Run: git config core.hooksPath .githooks' -Action {
        $hooksPath = (& git -C $RepoRoot config --get core.hooksPath 2>$null)
        if ($hooksPath -ne '.githooks') {
            Write-Host "Advisory: core.hooksPath is '$hooksPath' (recommended: '.githooks'). Run: git config core.hooksPath .githooks" -ForegroundColor Yellow
            return 'SKIP'
        }
        Write-Host "Git hooks active: $hooksPath"
    }

    Invoke-GateStep -Name 'Environment: com0com Virtual Ports (Optional)' -Action {
        $a = $env:CHINGSERIALS_TEST_PORT_A
        $b = $env:CHINGSERIALS_TEST_PORT_B
        if (-not $a -or -not $b) {
            Write-Host 'Optional env vars CHINGSERIALS_TEST_PORT_A / CHINGSERIALS_TEST_PORT_B not set (integration tests will skip cleanly).'
            return 'SKIP'
        }
        Write-Host "Configured virtual pair: $a <-> $b"
    }
}

function Invoke-DocsAndHygieneCheck {
    Invoke-GateStep -Name 'Docs: Relative Links & English-Only Guard' -Remediation 'Fix broken markdown links or remove non-English prose from AGENTS.md / docs/**' -Action {
        $docFiles = @((Get-Item (Join-Path $RepoRoot 'AGENTS.md'))) + @(Get-ChildItem (Join-Path $RepoRoot 'docs') -Recurse -Filter '*.md')
        $errors = [System.Collections.Generic.List[string]]::new()

        foreach ($f in $docFiles) {
            $text = Get-Content $f.FullName -Raw
            foreach ($m in [regex]::Matches($text, '\[[^\]]+\]\(([^)#\s]+)')) {
                $target = $m.Groups[1].Value
                if ($target -match '^(https?|mailto|file):') { continue }
                $resolved = Join-Path $f.DirectoryName $target
                if (-not (Test-Path $resolved)) {
                    $errors.Add("Broken link in $($f.FullName.Replace($RepoRoot + '\', '')): $target")
                }
            }

            # Allow intentional zh-CN examples only in localization.md and GBK test vector in 03-processing.md
            if ($f.Name -notin @('localization.md', '03-processing.md')) {
                $cjkLines = Select-String -Path $f.FullName -Pattern '[\u4e00-\u9fff]'
                foreach ($line in $cjkLines) {
                    $errors.Add("Unexpected CJK text in $($f.FullName.Replace($RepoRoot + '\', '')):$($line.LineNumber)")
                }
            }
        }

        if ($errors.Count -gt 0) {
            throw ($errors -join "`n")
        }
        Write-Host "Verified $($docFiles.Count) markdown docs: 0 broken links, strictly English-only."
    }

    Invoke-GateStep -Name 'Packages: Forbidden Dependencies & CPM Guard' -Remediation 'Remove forbidden packages (System.IO.Ports, System.Management) and keep versions in Directory.Packages.props' -Action {
        $errors = [System.Collections.Generic.List[string]]::new()
        $forbiddenPackages = @('System.IO.Ports', 'System.Management')

        if (Test-Path $PackagesProps) {
            $xmlText = Get-Content $PackagesProps -Raw
            foreach ($pkg in $forbiddenPackages) {
                if ($xmlText -match "Include=`"$([regex]::Escape($pkg))`"") {
                    $errors.Add("Forbidden package '$pkg' found in Directory.Packages.props")
                }
            }
        }

        $csprojs = Get-ChildItem (Join-Path $RepoRoot 'src'), (Join-Path $RepoRoot 'tests') -Recurse -Filter '*.csproj' -ErrorAction SilentlyContinue
        foreach ($proj in $csprojs) {
            $content = Get-Content $proj.FullName -Raw
            foreach ($pkg in $forbiddenPackages) {
                if ($content -match "Include=`"$([regex]::Escape($pkg))`"") {
                    $errors.Add("Forbidden package '$pkg' referenced in $($proj.Name)")
                }
            }
            if ($content -match '<PackageReference\b[^>]*\bVersion=') {
                $errors.Add("Inline PackageReference Version found in $($proj.Name); use Directory.Packages.props (CPM).")
            }
        }

        if ($errors.Count -gt 0) {
            throw ($errors -join "`n")
        }
        Write-Host 'Central Package Management and forbidden-package checks passed.'
    }
}

function Invoke-CodeFormatFix {
    Invoke-GateStep -Name 'Format: Auto-Fix (dotnet format)' -Action {
        if (-not (Test-Path $SlnPath)) {
            Write-Host 'ChingSerials.sln not scaffolded yet (pre-M0).'
            return 'SKIP'
        }
        & dotnet format $SlnPath --verbosity minimal
        if ($LASTEXITCODE -ne 0) { throw "dotnet format exited with code $LASTEXITCODE" }
    }
}

function Invoke-BuildAndUnitGate {
    param([string]$TestFilter = '')

    Invoke-GateStep -Name 'Format: Verify No Changes' -Remediation 'Run: pwsh scripts/verify.ps1 -Format' -Action {
        if (-not (Test-Path $SlnPath)) {
            Write-Host 'ChingSerials.sln not scaffolded yet (pre-M0).'
            return 'SKIP'
        }
        & dotnet format $SlnPath --verify-no-changes --verbosity minimal
        if ($LASTEXITCODE -ne 0) { throw "Formatting drift detected (exit $LASTEXITCODE)." }
    }

    Invoke-GateStep -Name 'Build: Release x64 (WarningsAsErrors)' -Remediation 'Fix compiler/analyzer/style warnings reported by dotnet build' -Action {
        if (-not (Test-Path $SlnPath)) {
            Write-Host 'ChingSerials.sln not scaffolded yet (pre-M0).'
            return 'SKIP'
        }
        & dotnet build $SlnPath -c Release -p:Platform=x64 --nologo
        if ($LASTEXITCODE -ne 0) { throw "dotnet build failed (exit $LASTEXITCODE)." }
    }

    Invoke-GateStep -Name 'Tests: ChingSerials.Core.Tests' -Remediation 'Fix failing unit or architecture/localization guard tests' -Action {
        if (-not (Test-Path $CoreTestProj)) {
            Write-Host 'ChingSerials.Core.Tests not scaffolded yet (pre-M0).'
            return 'SKIP'
        }
        $testArgs = @('test', $CoreTestProj, '-c', 'Release', '--no-build', '--nologo')
        if ($TestFilter) {
            $testArgs += @('--filter', $TestFilter)
        }
        & dotnet @testArgs
        if ($LASTEXITCODE -ne 0) { throw "Core.Tests failed (exit $LASTEXITCODE)." }
    }
}

function Invoke-FullExtraGates {
    Invoke-GateStep -Name 'Tests: ChingSerials.IntegrationTests' -Action {
        if (-not (Test-Path $IntegrationTestProj)) {
            Write-Host 'ChingSerials.IntegrationTests not scaffolded yet (pre-M0).'
            return 'SKIP'
        }
        & dotnet test $IntegrationTestProj -c Release --no-build --nologo
        if ($LASTEXITCODE -ne 0) { throw "IntegrationTests failed (exit $LASTEXITCODE)." }
    }

    # v2.1 (M11): MCP protocol/relay/pipe/headless tests live outside Core.Tests to keep it SDK-free.
    # Conditional so pre-M11 checkouts and M11.0 (spike only, no production projects) stay green.
    Invoke-GateStep -Name 'Tests: ChingSerials.Mcp.Tests' -Remediation 'Fix MCP protocol, relay, pipe election, or headless tests' -Action {
        if (-not (Test-Path $McpTestProj)) {
            Write-Host 'ChingSerials.Mcp.Tests not scaffolded yet (pre-M11).'
            return 'SKIP'
        }
        & dotnet test $McpTestProj -c Release --no-build --nologo
        if ($LASTEXITCODE -ne 0) { throw "Mcp.Tests failed (exit $LASTEXITCODE)." }
    }

    Invoke-GateStep -Name 'Publish: WinUI 3 Unpackaged Self-Contained Smoke Check' -Remediation 'Verify WindowsPackageType=None, WindowsAppSDKSelfContained=true, EnableMsixTooling=true in App.csproj' -Action {
        if (-not (Test-Path $AppProj)) {
            Write-Host 'ChingSerials.App not scaffolded yet (pre-M0).'
            return 'SKIP'
        }
        $publishDir = Join-Path $RepoRoot 'publish\win-x64'
        if (Test-Path $publishDir) { Remove-Item -Recurse -Force $publishDir }

        $numericVersion = if ($Version -match '^(\d+\.\d+\.\d+(?:\.\d+)?)') { $Matches[1] } else { '0.0.3' }
        & dotnet publish $AppProj -c Release -r win-x64 --self-contained -p:Platform=x64 -p:Version=$numericVersion -p:InformationalVersion=$Version -o $publishDir --nologo
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed (exit $LASTEXITCODE)." }

        $exe = Join-Path $publishDir 'ChingSerials.App.exe'
        $pri = Join-Path $publishDir 'resources.pri'
        $icon = Join-Path $publishDir 'Assets\AppIcon.ico'
        $xbf = Get-ChildItem $publishDir -Recurse -Filter '*.xbf' -ErrorAction SilentlyContinue

        if (-not (Test-Path $exe)) { throw "Missing published executable: $exe" }
        if (-not (Test-Path $pri)) { throw "Missing resources.pri (is EnableMsixTooling=true set?)" }
        if (-not (Test-Path $icon)) { throw "Missing published application icon: $icon" }

        $priAscii = [System.Text.Encoding]::ASCII.GetString([System.IO.File]::ReadAllBytes($pri))
        $hasEmbeddedXbf = $priAscii.Contains('App.xbf') -and $priAscii.Contains('MainWindow.xbf')

        if ((-not $xbf -or $xbf.Count -eq 0) -and -not $hasEmbeddedXbf) {
            throw "No compiled .xbf files found (neither loose nor embedded in resources.pri — is EnableMsixTooling=true set?)"
        }

        if ($xbf -and $xbf.Count -gt 0) {
            Write-Host "Publish verified: exe present, resources.pri present, $($xbf.Count) loose .xbf files found."
        }
        else {
            Write-Host "Publish verified: exe present, resources.pri present (App.xbf & MainWindow.xbf embedded in resources.pri)."
        }
    }
}

function Invoke-ReleasePackaging {
    Invoke-GateStep -Name 'Release: Portable ZIP & SHA256SUMS' -Action {
        $publishDir = Join-Path $RepoRoot 'publish\win-x64'
        if (-not (Test-Path $publishDir)) {
            Write-Host 'Publish output not present (pre-M0).'
            return 'SKIP'
        }
        $distDir = Join-Path $RepoRoot 'dist'
        New-Item -ItemType Directory -Force -Path $distDir | Out-Null
        $zipName = "ChingSerials-$Version-win-x64-portable.zip"
        $zipPath = Join-Path $distDir $zipName
        if (Test-Path $zipPath) { Remove-Item -Force $zipPath }

        Compress-Archive -Path (Join-Path $publishDir '*') -DestinationPath $zipPath -CompressionLevel Optimal
        $hash = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
        Set-Content -Path (Join-Path $distDir 'SHA256SUMS.txt') -Value "$hash  $zipName" -Encoding Ascii
        Write-Host "Created $zipName (SHA256: $hash)"
    }
}

# --- Execution Plan ---
if ($Doctor) {
    Invoke-DoctorCheck
}
if ($Format) {
    Invoke-CodeFormatFix
}
if ($Docs) {
    Invoke-DocsAndHygieneCheck
}
if ($Milestone) {
    $filterMap = @{
        'M0'  = 'FullyQualifiedName~ArchitectureGuard|FullyQualifiedName~LocalizationGuard'
        'M1'  = 'FullyQualifiedName~Contracts|FullyQualifiedName~Discovery|FullyQualifiedName~Transport|FullyQualifiedName~Processing'
        'M2'  = 'FullyQualifiedName~Session'
        'M3'  = 'FullyQualifiedName~Viewport|FullyQualifiedName~ArchitectureGuard'
        'M4'  = 'FullyQualifiedName~Storage|FullyQualifiedName~Automation'
        'M5'  = ''
        'M6'  = 'FullyQualifiedName~AutoReply|FullyQualifiedName~Checksum'
        'M7'  = 'FullyQualifiedName~PortLease|FullyQualifiedName~PortSession|FullyQualifiedName~ArchitectureGuard|FullyQualifiedName~Localization'
        'M8'  = 'FullyQualifiedName~Waveform|FullyQualifiedName~ArchitectureGuard|FullyQualifiedName~Localization'
        'M9'  = 'FullyQualifiedName~BusMonitor|FullyQualifiedName~NullFrameStore|FullyQualifiedName~ReadOnlySerialTransport|FullyQualifiedName~Exporter|FullyQualifiedName~Recorder|FullyQualifiedName~ArchitectureGuard|FullyQualifiedName~Localization'
        'M10' = 'FullyQualifiedName~InteractiveSequence|FullyQualifiedName~SequenceDefinition|FullyQualifiedName~ArchitectureGuard|FullyQualifiedName~Localization'
        'M11' = 'FullyQualifiedName~Mcp|FullyQualifiedName~FrameQuery|FullyQualifiedName~TabArbiter|FullyQualifiedName~ArchitectureGuard|FullyQualifiedName~Localization'
    }
    Invoke-DocsAndHygieneCheck
    Invoke-BuildAndUnitGate -TestFilter $filterMap[$Milestone]
    if ($Milestone -in @('M0', 'M5', 'M6', 'M7', 'M8', 'M9', 'M10', 'M11')) {
        Invoke-FullExtraGates
    }
}
elseif ($Release) {
    Invoke-DocsAndHygieneCheck
    Invoke-BuildAndUnitGate
    Invoke-FullExtraGates
    Invoke-ReleasePackaging
}
elseif ($Full) {
    Invoke-DocsAndHygieneCheck
    Invoke-BuildAndUnitGate
    Invoke-FullExtraGates
}
elseif ($Fast) {
    Invoke-DocsAndHygieneCheck
    Invoke-BuildAndUnitGate
}

# --- Structured Summary ---
Write-Host "`n================ Verification Summary ================" -ForegroundColor White
$Results | Format-Table -AutoSize
if ($Script:HasFailure) {
    Write-Host 'RESULT: FAILED — Fix the items above before committing or handing off.' -ForegroundColor Red
    exit 1
}
Write-Host 'RESULT: PASSED' -ForegroundColor Green
exit 0
