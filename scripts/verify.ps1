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
    [ValidateSet('', 'M0', 'M1', 'M2', 'M3', 'M4', 'M5', 'M6', 'M7', 'M8', 'M9', 'M10', 'M11', 'M12', 'M13', 'M14')]
    [string]$Milestone = '',
    [string]$Version = '0.0.8'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Process hygiene: never leave lingering MSBuild server/node processes behind. A stalled node can
# keep file handles open and cause subsequent gates (or CI shutdown) to hang indefinitely.
$env:MSBUILDDISABLENODEREUSE = '1'
$env:DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER = '1'

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$SlnPath = Join-Path $RepoRoot 'ChingSerials.sln'
$AppProj = Join-Path $RepoRoot 'src\ChingSerials.App\ChingSerials.App.csproj'
$McpProj = Join-Path $RepoRoot 'src\ChingSerials.Mcp\ChingSerials.Mcp.csproj'
$CliProj = Join-Path $RepoRoot 'src\ChingSerials.Cli\ChingSerials.Cli.csproj'
$CoreTestProj = Join-Path $RepoRoot 'tests\ChingSerials.Core.Tests\ChingSerials.Core.Tests.csproj'
$IntegrationTestProj = Join-Path $RepoRoot 'tests\ChingSerials.IntegrationTests\ChingSerials.IntegrationTests.csproj'
$McpTestProj = Join-Path $RepoRoot 'tests\ChingSerials.Mcp.Tests\ChingSerials.Mcp.Tests.csproj'
$AppTestProj = Join-Path $RepoRoot 'tests\ChingSerials.App.Tests\ChingSerials.App.Tests.csproj'
$CliTestProj = Join-Path $RepoRoot 'tests\ChingSerials.Cli.Tests\ChingSerials.Cli.Tests.csproj'
$PackagesProps = Join-Path $RepoRoot 'Directory.Packages.props'
$BlameHangTimeout = '30s'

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

function New-DotNetTestArguments {
    param(
        [Parameter(Mandatory)][string]$Project,
        [string]$Filter = '',
        [switch]$NoBuild
    )

    $arguments = [System.Collections.Generic.List[string]]::new()
    foreach ($argument in @('test', $Project, '-c', 'Release')) {
        $arguments.Add($argument)
    }
    if ($NoBuild) {
        $arguments.Add('--no-build')
    }
    if ($Filter) {
        $arguments.Add('--filter')
        $arguments.Add($Filter)
    }
    $arguments.Add('--blame-hang-timeout')
    $arguments.Add($BlameHangTimeout)
    $arguments.Add('--nologo')
    return $arguments.ToArray()
}

# Runs a dotnet command (for example `dotnet format`) with a hard wall-clock guard. A stalled
# Roslyn workspace load must fail the gate cleanly instead of hanging forever; on timeout the whole
# process tree is killed.
function Invoke-DotNetWithTimeout {
    param(
        [Parameter(Mandatory)][string]$Label,
        [Parameter(Mandatory)][string[]]$Arguments,
        [int]$TimeoutMs = 300000
    )

    $startInfo = [System.Diagnostics.ProcessStartInfo]::new('dotnet')
    foreach ($arg in $Arguments) {
        $startInfo.ArgumentList.Add($arg)
    }
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true

    $process = [System.Diagnostics.Process]::Start($startInfo)
    if ($null -eq $process) {
        throw "Failed to launch dotnet for $Label."
    }

    try {
        $stdoutTask = $process.StandardOutput.ReadToEndAsync()
        $stderrTask = $process.StandardError.ReadToEndAsync()

        if (-not $process.WaitForExit($TimeoutMs)) {
            & taskkill /PID $process.Id /T /F 2>$null | Out-Null
            throw "$Label timed out after $([int]($TimeoutMs / 1000))s; the process tree was killed."
        }

        $stdoutText = if ($stdoutTask.Wait(5000)) { $stdoutTask.Result } else { '' }
        $stderrText = if ($stderrTask.Wait(5000)) { $stderrTask.Result } else { '' }
        if ($stdoutText) { Write-Host $stdoutText.TrimEnd() }
        if ($stderrText) { Write-Host $stderrText.TrimEnd() }

        if ($process.ExitCode -ne 0) {
            throw "$Label exited with code $($process.ExitCode)."
        }
    }
    finally {
        if (-not $process.HasExited) {
            $process.Kill($true)
            $process.WaitForExit(5000) | Out-Null
        }
        $process.Dispose()
    }
}

function Get-McpAppProcessCount {
    @(Get-Process -Name 'ChingSerials.App' -ErrorAction SilentlyContinue).Count
}

# Runs the published cserial.exe non-interactively (stdin is a closed pipe, so Spec 13 §8 stream
# mode is selected) with redirected stdout/stderr and a hard wall-clock guard.
function Invoke-CliSmokeProcess {
    param(
        [Parameter(Mandatory)][string]$ExePath,
        [Parameter(Mandatory)][string[]]$Arguments,
        [int]$TimeoutMs = 15000
    )

    $startInfo = [System.Diagnostics.ProcessStartInfo]::new($ExePath)
    foreach ($argument in $Arguments) {
        $startInfo.ArgumentList.Add($argument)
    }
    $startInfo.RedirectStandardInput = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true

    $process = [System.Diagnostics.Process]::Start($startInfo)
    if ($null -eq $process) {
        throw "Failed to launch cserial.exe for: $($Arguments -join ' ')"
    }

    try {
        $process.StandardInput.Close()
        $stdoutTask = $process.StandardOutput.ReadToEndAsync()
        $stderrTask = $process.StandardError.ReadToEndAsync()

        if (-not $process.WaitForExit($TimeoutMs)) {
            & taskkill /PID $process.Id /T /F 2>$null | Out-Null
            throw "cserial $($Arguments -join ' ') timed out after $TimeoutMs ms."
        }

        $stdoutText = if ($stdoutTask.Wait(5000)) { $stdoutTask.Result } else { '' }
        $stderrText = if ($stderrTask.Wait(5000)) { $stderrTask.Result } else { '' }
        return [pscustomobject]@{
            ExitCode = $process.ExitCode
            Stdout   = $stdoutText
            Stderr   = $stderrText
        }
    }
    finally {
        if (-not $process.HasExited) {
            $process.Kill($true)
            $process.WaitForExit(5000) | Out-Null
        }
        $process.Dispose()
    }
}

function Read-McpJsonLine {
    param(
        [Parameter(Mandatory)][System.IO.StreamReader]$Reader,
        [int]$TimeoutMs = 15000
    )

    $task = $Reader.ReadLineAsync()
    if (-not $task.Wait($TimeoutMs)) {
        throw "Timed out after $TimeoutMs ms waiting for MCP JSON-RPC output."
    }
    $line = $task.Result
    if ($null -eq $line) {
        throw 'The MCP process closed stdout unexpectedly.'
    }
    return ($line | ConvertFrom-Json)
}

function Read-McpJsonResponse {
    param(
        [Parameter(Mandatory)][System.IO.StreamReader]$Reader,
        [Parameter(Mandatory)][long]$Id,
        [int]$TimeoutMs = 15000
    )

    $deadline = (Get-Date).AddMilliseconds($TimeoutMs)
    while ((Get-Date) -lt $deadline) {
        $remaining = [int][Math]::Max(1, ($deadline - (Get-Date)).TotalMilliseconds)
        $message = Read-McpJsonLine -Reader $Reader -TimeoutMs $remaining
        $idProperty = $message.PSObject.Properties['id']
        if ($null -ne $idProperty -and $null -ne $idProperty.Value -and [long]$idProperty.Value -eq $Id) {
            return $message
        }
    }
    throw "Timed out waiting for JSON-RPC response id=$Id."
}

function Send-McpJsonMessage {
    param(
        [Parameter(Mandatory)][System.IO.StreamWriter]$Writer,
        [Parameter(Mandatory)][hashtable]$Message
    )

    $Writer.WriteLine(($Message | ConvertTo-Json -Depth 12 -Compress))
    $Writer.Flush()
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

            # Allow intentional zh-CN prose only in localized user guides (docs/guide/zh-CN/**),
            # localization.md examples, and GBK test vectors in 03-processing.md.
            $relativePath = $f.FullName.Substring($RepoRoot.Length + 1).Replace('\', '/')
            $isLocalizedUserGuide = $relativePath -like 'docs/guide/zh-CN/*'
            if (-not $isLocalizedUserGuide -and $f.Name -notin @('localization.md', '03-processing.md')) {
                $cjkLines = Select-String -Path $f.FullName -Pattern '[\u4e00-\u9fff]'
                foreach ($line in $cjkLines) {
                    $errors.Add("Unexpected CJK text in $($f.FullName.Replace($RepoRoot + '\', '')):$($line.LineNumber)")
                }
            }
        }

        if ($errors.Count -gt 0) {
            throw ($errors -join "`n")
        }
        Write-Host "Verified $($docFiles.Count) markdown docs: 0 broken links, English-only guard passed (localized user guides scoped to docs/guide/zh-CN/)."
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
        Invoke-DotNetWithTimeout -Label 'dotnet format' -Arguments @('format', $SlnPath, '--verbosity', 'minimal')
    }
}

function Invoke-BuildAndUnitGate {
    param([string]$TestFilter = '')

    Invoke-GateStep -Name 'Format: Verify No Changes' -Remediation 'Run: pwsh scripts/verify.ps1 -Format' -Action {
        if (-not (Test-Path $SlnPath)) {
            Write-Host 'ChingSerials.sln not scaffolded yet (pre-M0).'
            return 'SKIP'
        }
        Invoke-DotNetWithTimeout -Label 'dotnet format --verify-no-changes' `
            -Arguments @('format', $SlnPath, '--verify-no-changes', '--verbosity', 'minimal')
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
        $testArgs = New-DotNetTestArguments -Project $CoreTestProj -Filter $TestFilter -NoBuild
        & dotnet @testArgs
        if ($LASTEXITCODE -ne 0) { throw "Core.Tests failed (exit $LASTEXITCODE)." }
    }

    # v2.2 (M13): pure CLI logic, fake-console session host, and CLI architecture guard tests.
    Invoke-GateStep -Name 'Tests: ChingSerials.Cli.Tests' -Remediation 'Fix failing CLI unit or architecture guard tests' -Action {
        if (-not (Test-Path $CliTestProj)) {
            Write-Host 'ChingSerials.Cli.Tests not scaffolded yet (pre-M13).'
            return 'SKIP'
        }
        $testArgs = New-DotNetTestArguments -Project $CliTestProj -NoBuild
        & dotnet @testArgs
        if ($LASTEXITCODE -ne 0) { throw "Cli.Tests failed (exit $LASTEXITCODE)." }
    }

    # v2.1 (M11) Z2: prove the MCP SDK / ASP.NET Core assemblies are never loaded when MCP is
    # disabled. App.Tests is intentionally outside the solution, so this step builds it (no --no-build).
    Invoke-GateStep -Name 'Tests: MCP Zero-Side-Effect (Z2)' -Remediation 'Ensure no MCP SDK/ASP.NET type loads while MCP is disabled (Spec 12 Z2)' -Action {
        if (-not (Test-Path $AppTestProj)) {
            Write-Host 'ChingSerials.App.Tests not scaffolded yet (pre-M11).'
            return 'SKIP'
        }
        & dotnet test $AppTestProj -c Release -p:Platform=x64 --filter 'FullyQualifiedName~McpZeroSideEffect' --blame-hang-timeout $BlameHangTimeout --nologo
        if ($LASTEXITCODE -ne 0) { throw "MCP zero-side-effect tests failed (exit $LASTEXITCODE)." }
    }
}

function Invoke-FullExtraGates {
    Invoke-GateStep -Name 'Tests: ChingSerials.IntegrationTests' -Action {
        if (-not (Test-Path $IntegrationTestProj)) {
            Write-Host 'ChingSerials.IntegrationTests not scaffolded yet (pre-M0).'
            return 'SKIP'
        }
        $testArgs = New-DotNetTestArguments -Project $IntegrationTestProj -NoBuild
        & dotnet @testArgs
        if ($LASTEXITCODE -ne 0) { throw "IntegrationTests failed (exit $LASTEXITCODE)." }
    }

    # v2.1 (M11): MCP protocol/relay/pipe/headless tests live outside Core.Tests to keep it SDK-free.
    # Conditional so pre-M11 checkouts and M11.0 (spike only, no production projects) stay green.
    Invoke-GateStep -Name 'Tests: ChingSerials.Mcp.Tests' -Remediation 'Fix MCP protocol, relay, pipe election, or headless tests' -Action {
        if (-not (Test-Path $McpTestProj)) {
            Write-Host 'ChingSerials.Mcp.Tests not scaffolded yet (pre-M11).'
            return 'SKIP'
        }
        $testArgs = New-DotNetTestArguments -Project $McpTestProj -NoBuild
        & dotnet @testArgs
        if ($LASTEXITCODE -ne 0) { throw "Mcp.Tests failed (exit $LASTEXITCODE)." }
    }

    # v2.1 (M11): the app-layer arbitration/HTTP tests exercise WinUI-typed code, so they live in a
    # dedicated project. Conditional to keep pre-M11 checkouts green.
    Invoke-GateStep -Name 'Tests: ChingSerials.App.Tests' -Remediation 'Fix App-layer MCP host, arbitration, or binding tests' -Action {
        if (-not (Test-Path $AppTestProj)) {
            Write-Host 'ChingSerials.App.Tests not scaffolded yet (pre-M11).'
            return 'SKIP'
        }
        & dotnet test $AppTestProj -c Release -p:Platform=x64 --blame-hang-timeout $BlameHangTimeout --nologo
        if ($LASTEXITCODE -ne 0) { throw "App.Tests failed (exit $LASTEXITCODE)." }
    }

    Invoke-GateStep -Name 'Publish: WinUI 3 Unpackaged Self-Contained Smoke Check' -Remediation 'Verify WindowsPackageType=None, WindowsAppSDKSelfContained=true, EnableMsixTooling=true in App.csproj' -Action {
        if (-not (Test-Path $AppProj)) {
            Write-Host 'ChingSerials.App not scaffolded yet (pre-M0).'
            return 'SKIP'
        }
        $publishDir = Join-Path $RepoRoot 'publish\win-x64'
        if (Test-Path $publishDir) { Remove-Item -Recurse -Force $publishDir }

        $numericVersion = if ($Version -match '^(\d+\.\d+\.\d+(?:\.\d+)?)') { $Matches[1] } else { '0.0.8' }
        & dotnet publish $AppProj -c Release -r win-x64 --self-contained -p:Platform=x64 -p:PublishReadyToRun=true -p:Version=$numericVersion -p:InformationalVersion=$Version -o $publishDir --nologo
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

        # --- v2.1 (M11): stage the companion ChingSerials.Mcp.exe beside the GUI ---
        if ($McpProj -and (Test-Path $McpProj)) {
            $stageDir = Join-Path $env:TEMP ("ching-mcp-stage-" + [guid]::NewGuid().ToString('N'))
            New-Item -ItemType Directory -Force -Path $stageDir | Out-Null
            try {
                & dotnet publish $McpProj -c Release -r win-x64 --self-contained -p:Platform=x64 -p:PublishReadyToRun=true -p:Version=$numericVersion -p:InformationalVersion=$Version -o $stageDir --nologo
                if ($LASTEXITCODE -ne 0) { throw "dotnet publish ChingSerials.Mcp failed (exit $LASTEXITCODE)." }

                $mcpArtifacts = @(
                    'ChingSerials.Mcp.exe',
                    'ChingSerials.Mcp.dll',
                    'ChingSerials.Mcp.deps.json',
                    'ChingSerials.Mcp.runtimeconfig.json',
                    'ChingSerials.Mcp.Protocol.dll'
                )
                foreach ($artifact in $mcpArtifacts) {
                    $source = Join-Path $stageDir $artifact
                    if (-not (Test-Path $source)) { throw "MCP publish output is missing '$artifact'." }
                    Copy-Item -Path $source -Destination (Join-Path $publishDir $artifact) -Force
                }

                # Stage MCP-only dependencies without overwriting the WinUI/App runtime files that
                # were already published (the two executables share the self-contained runtime).
                Get-ChildItem -Path $stageDir -Filter '*.dll' -File | ForEach-Object {
                    $destination = Join-Path $publishDir $_.Name
                    if (-not (Test-Path $destination)) {
                        Copy-Item -Path $_.FullName -Destination $destination -Force
                    }
                }

                foreach ($artifact in $mcpArtifacts) {
                    if (-not (Test-Path (Join-Path $publishDir $artifact))) {
                        throw "Staged MCP artifact '$artifact' is missing from publish\win-x64."
                    }
                }
                Write-Host 'Staged ChingSerials.Mcp.exe and its companion artifacts into publish\win-x64.'
            }
            finally {
                Remove-Item -Path $stageDir -Recurse -Force -ErrorAction SilentlyContinue
            }

            $publishedMcpExe = Join-Path $publishDir 'ChingSerials.Mcp.exe'

            # Smoke 1: local discovery must answer without launching the GUI.
            $appProcessCountBefore = Get-McpAppProcessCount
            $startInfo = [System.Diagnostics.ProcessStartInfo]::new($publishedMcpExe)
            $startInfo.RedirectStandardInput = $true
            $startInfo.RedirectStandardOutput = $true
            $startInfo.RedirectStandardError = $true
            $startInfo.UseShellExecute = $false
            $startInfo.CreateNoWindow = $true
            $mcpProcess = [System.Diagnostics.Process]::Start($startInfo)
            if ($null -eq $mcpProcess) { throw 'Unable to start the published ChingSerials.Mcp.exe relay.' }
            $mcpStderrTask = $mcpProcess.StandardError.ReadToEndAsync()
            try {
                Send-McpJsonMessage -Writer $mcpProcess.StandardInput -Message @{
                    jsonrpc = '2.0'
                    id = 1
                    method = 'initialize'
                    params = @{
                        protocolVersion = '2025-11-25'
                        capabilities = @{}
                        clientInfo = @{ name = 'verify-ps1'; version = '1.0' }
                    }
                }
                $initialize = Read-McpJsonResponse -Reader $mcpProcess.StandardOutput -Id 1
                if ($null -eq $initialize.result.PSObject.Properties['serverInfo']) {
                    throw 'Published relay did not return serverInfo for initialize.'
                }

                Send-McpJsonMessage -Writer $mcpProcess.StandardInput -Message @{
                    jsonrpc = '2.0'
                    id = 2
                    method = 'tools/list'
                    params = @{}
                }
                $toolsResponse = Read-McpJsonResponse -Reader $mcpProcess.StandardOutput -Id 2
                $toolNames = @($toolsResponse.result.tools | ForEach-Object { $_.name })
                $expectedTools = @(
                    'serial_discover', 'serial_connection', 'serial_read', 'serial_send',
                    'serial_run_sequence', 'serial_waveform_summary', 'serial_control_pins', 'serial_log'
                )
                if ($toolNames.Count -ne 8) { throw "Published relay advertised $($toolNames.Count) tools; expected 8." }
                foreach ($expected in $expectedTools) {
                    if ($toolNames -notcontains $expected) { throw "Published relay is missing tool '$expected'." }
                }

                $exitStopwatch = [System.Diagnostics.Stopwatch]::StartNew()
                $mcpProcess.StandardInput.Close()
                if (-not $mcpProcess.WaitForExit(10000)) {
                    throw 'Published relay did not exit after stdin EOF.'
                }
                $exitStopwatch.Stop()
                if ($mcpProcess.ExitCode -ne 0) { throw "Published relay exited with code $($mcpProcess.ExitCode)." }
                # Spec 12 §2.3 targets 250 ms; allow 1000 ms for loaded CI schedulers.
                if ($exitStopwatch.ElapsedMilliseconds -gt 1000) {
                    throw "Published relay took $($exitStopwatch.ElapsedMilliseconds) ms to exit after stdin EOF (budget 1000 ms)."
                }

                $appProcessCountAfter = Get-McpAppProcessCount
                if ($appProcessCountAfter -gt $appProcessCountBefore) {
                    throw 'The published relay spawned a ChingSerials.App process for a local tools/list call.'
                }
                Write-Host "Published relay smoke 1 passed: local initialize + tools/list (8 tools), clean exit in $($exitStopwatch.ElapsedMilliseconds) ms, no GUI spawned."
            }
            catch {
                $stderrDiag = if ($mcpStderrTask.Wait(1000)) { $mcpStderrTask.Result.Trim() } else { '' }
                if ($stderrDiag) { Write-Host "Relay stderr:`n$stderrDiag" -ForegroundColor Yellow }
                throw
            }
            finally {
                if (-not $mcpProcess.HasExited) {
                    $mcpProcess.Kill($true)
                    $mcpProcess.WaitForExit(5000) | Out-Null
                }
                $null = $mcpStderrTask.Wait(1000)
                $mcpProcess.Dispose()
            }

            # Smoke 2: explicit --headless must answer serial_discover over stdio.
            $headlessInfo = [System.Diagnostics.ProcessStartInfo]::new($publishedMcpExe)
            $headlessInfo.ArgumentList.Add('--headless')
            $headlessInfo.RedirectStandardInput = $true
            $headlessInfo.RedirectStandardOutput = $true
            $headlessInfo.RedirectStandardError = $true
            $headlessInfo.UseShellExecute = $false
            $headlessInfo.CreateNoWindow = $true
            $headlessProcess = [System.Diagnostics.Process]::Start($headlessInfo)
            if ($null -eq $headlessProcess) { throw 'Unable to start the published ChingSerials.Mcp.exe --headless.' }
            $headlessStderrTask = $headlessProcess.StandardError.ReadToEndAsync()
            try {
                Send-McpJsonMessage -Writer $headlessProcess.StandardInput -Message @{
                    jsonrpc = '2.0'
                    id = 1
                    method = 'initialize'
                    params = @{
                        protocolVersion = '2025-11-25'
                        capabilities = @{}
                        clientInfo = @{ name = 'verify-ps1'; version = '1.0' }
                    }
                }
                $null = Read-McpJsonResponse -Reader $headlessProcess.StandardOutput -Id 1
                Send-McpJsonMessage -Writer $headlessProcess.StandardInput -Message @{
                    jsonrpc = '2.0'
                    method = 'notifications/initialized'
                }
                Send-McpJsonMessage -Writer $headlessProcess.StandardInput -Message @{
                    jsonrpc = '2.0'
                    id = 3
                    method = 'tools/call'
                    params = @{
                        name = 'serial_discover'
                        arguments = @{}
                    }
                }
                $discover = Read-McpJsonResponse -Reader $headlessProcess.StandardOutput -Id 3
                $errorProperty = $discover.PSObject.Properties['error']
                if ($null -ne $errorProperty -and $null -ne $errorProperty.Value) {
                    throw "Headless serial_discover returned a JSON-RPC error: $($errorProperty.Value | ConvertTo-Json -Compress)"
                }
                $isErrorProperty = $discover.result.PSObject.Properties['isError']
                if ($null -ne $isErrorProperty -and $isErrorProperty.Value -eq $true) {
                    throw 'Headless serial_discover returned isError=true.'
                }
                $structuredProperty = $discover.result.PSObject.Properties['structuredContent']
                if ($null -eq $structuredProperty -or $null -eq $structuredProperty.Value) {
                    throw 'Headless serial_discover returned no structuredContent.'
                }
                $hostRoleProperty = $structuredProperty.Value.PSObject.Properties['host_role']
                if ($null -eq $hostRoleProperty -or $hostRoleProperty.Value -ne 'headless') {
                    $reported = if ($null -ne $hostRoleProperty) { $hostRoleProperty.Value } else { '<missing>' }
                    throw "Headless serial_discover reported host_role '$reported'; expected 'headless'."
                }

                $headlessProcess.StandardInput.Close()
                if (-not $headlessProcess.WaitForExit(15000)) {
                    throw 'Published --headless server did not exit after stdin EOF.'
                }
                if ($headlessProcess.ExitCode -ne 0) { throw "Published --headless server exited with code $($headlessProcess.ExitCode)." }
                Write-Host 'Published relay smoke 2 passed: --headless serial_discover round-trip and clean exit.'
            }
            catch {
                $stderrDiag = if ($headlessStderrTask.Wait(1000)) { $headlessStderrTask.Result.Trim() } else { '' }
                if ($stderrDiag) { Write-Host "Headless stderr:`n$stderrDiag" -ForegroundColor Yellow }
                throw
            }
            finally {
                if (-not $headlessProcess.HasExited) {
                    $headlessProcess.Kill($true)
                    $headlessProcess.WaitForExit(5000) | Out-Null
                }
                $null = $headlessStderrTask.Wait(1000)
                $headlessProcess.Dispose()
            }
        }
        else {
            Write-Host 'ChingSerials.Mcp project not present; skipping companion relay staging and smoke tests.'
        }

        # --- v2.2 (M13): stage cserial.exe beside App + MCP, assert Core parity, run §11.3 smoke ---
        if ($CliProj -and (Test-Path $CliProj)) {
            $cliStageDir = Join-Path $env:TEMP ("ching-cli-stage-" + [guid]::NewGuid().ToString('N'))
            New-Item -ItemType Directory -Force -Path $cliStageDir | Out-Null
            try {
                # PublishReadyToRun must match the App publish setting (M13.0 Q6/Q7/Q14): both App and CLI
                # publish with R2R=true so ChingSerials.Core.dll stays deterministic and SHA-256 identical.
                & dotnet publish $CliProj -c Release -r win-x64 --self-contained -p:Platform=x64 -p:PublishReadyToRun=true -p:Version=$numericVersion -p:InformationalVersion=$Version -o $cliStageDir --nologo
                if ($LASTEXITCODE -ne 0) { throw "dotnet publish ChingSerials.Cli failed (exit $LASTEXITCODE)." }

                $cliArtifacts = @(
                    'cserial.exe',
                    'cserial.dll',
                    'cserial.deps.json',
                    'cserial.runtimeconfig.json'
                )
                foreach ($artifact in $cliArtifacts) {
                    $source = Join-Path $cliStageDir $artifact
                    if (-not (Test-Path $source)) { throw "CLI publish output is missing '$artifact'." }
                    Copy-Item -Path $source -Destination (Join-Path $publishDir $artifact) -Force
                }

                # Stage CLI-only dependencies without overwriting the shared WinUI/MCP runtime files.
                Get-ChildItem -Path $cliStageDir -Filter '*.dll' -File | ForEach-Object {
                    $destination = Join-Path $publishDir $_.Name
                    if (-not (Test-Path $destination)) {
                        Copy-Item -Path $_.FullName -Destination $destination -Force
                    }
                }

                # Spec 13 §12: version & SHA-256 parity between the CLI-staged and published Core dll.
                $publishedCore = Join-Path $publishDir 'ChingSerials.Core.dll'
                $stagedCore = Join-Path $cliStageDir 'ChingSerials.Core.dll'
                if (-not (Test-Path $publishedCore)) { throw "Published ChingSerials.Core.dll is missing from publish\win-x64." }
                if (-not (Test-Path $stagedCore)) { throw "CLI publish output is missing 'ChingSerials.Core.dll'." }

                $publishedCoreHash = (Get-FileHash -Path $publishedCore -Algorithm SHA256).Hash
                $stagedCoreHash = (Get-FileHash -Path $stagedCore -Algorithm SHA256).Hash
                if ($publishedCoreHash -ne $stagedCoreHash) {
                    throw "ChingSerials.Core.dll SHA-256 mismatch between publish\win-x64 ($publishedCoreHash) and the CLI stage ($stagedCoreHash); is PublishReadyToRun accidentally enabled for the CLI?"
                }

                $publishedCoreVersion = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($publishedCore).FileVersion
                $stagedCoreVersion = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($stagedCore).FileVersion
                if ($publishedCoreVersion -ne $stagedCoreVersion) {
                    throw "ChingSerials.Core.dll FileVersion mismatch between publish\win-x64 ($publishedCoreVersion) and the CLI stage ($stagedCoreVersion)."
                }

                $cliDeps = Get-Content -Path (Join-Path $publishDir 'cserial.deps.json') -Raw | ConvertFrom-Json
                $librariesProperty = $cliDeps.PSObject.Properties['libraries']
                if ($null -eq $librariesProperty -or $null -eq $librariesProperty.Value) {
                    throw 'cserial.deps.json has no libraries section.'
                }
                $coreLibraryEntries = @($librariesProperty.Value.PSObject.Properties.Name | Where-Object { $_ -like 'ChingSerials.Core/*' })
                if ($coreLibraryEntries.Count -ne 1) {
                    throw "cserial.deps.json must contain exactly one ChingSerials.Core library entry; found $($coreLibraryEntries.Count)."
                }
                $coreLibraryVersion = $coreLibraryEntries[0] -replace '^ChingSerials\.Core/', ''
                if (-not $coreLibraryVersion.StartsWith($numericVersion, [System.StringComparison]::Ordinal)) {
                    throw "cserial.deps.json references ChingSerials.Core/$coreLibraryVersion, which does not match version '$numericVersion'."
                }

                Write-Host "Staged cserial.exe into publish\win-x64 (Core SHA-256 $publishedCoreHash, FileVersion $publishedCoreVersion, deps ChingSerials.Core/$coreLibraryVersion)."
            }
            finally {
                Remove-Item -Path $cliStageDir -Recurse -Force -ErrorAction SilentlyContinue
            }

            # Spec 13 §11.3: smoke the published cserial.exe exactly as shipped.
            $publishedCliExe = Join-Path $publishDir 'cserial.exe'
            if (-not (Test-Path $publishedCliExe)) { throw "Staged executable '$publishedCliExe' is missing." }

            $appProcessCountBefore = Get-McpAppProcessCount

            $versionSmoke = Invoke-CliSmokeProcess -ExePath $publishedCliExe -Arguments @('--version')
            if ($versionSmoke.ExitCode -ne 0) {
                throw "cserial --version exited with code $($versionSmoke.ExitCode) (expected 0). stderr: $($versionSmoke.Stderr.Trim())"
            }
            if ($versionSmoke.Stdout.Trim() -notmatch '^cserial ') {
                throw "cserial --version did not print a 'cserial <version>' banner: '$($versionSmoke.Stdout.Trim())'"
            }

            $lsSmoke = Invoke-CliSmokeProcess -ExePath $publishedCliExe -Arguments @('ls', '--json')
            if ($lsSmoke.ExitCode -ne 0) {
                throw "cserial ls --json exited with code $($lsSmoke.ExitCode) (expected 0). stderr: $($lsSmoke.Stderr.Trim())"
            }
            $lsJsonText = $lsSmoke.Stdout.Trim()
            # ConvertFrom-Json unwraps arrays into pipeline items, so validate the raw array shape first.
            if (-not ($lsJsonText.StartsWith('[') -and $lsJsonText.EndsWith(']'))) {
                throw "cserial ls --json did not emit a JSON array: '$lsJsonText'"
            }
            try {
                $null = $lsJsonText | ConvertFrom-Json
            }
            catch {
                throw "cserial ls --json emitted invalid JSON: $($_.Exception.Message). Output: '$lsJsonText'"
            }

            $missingPortSmoke = Invoke-CliSmokeProcess -ExePath $publishedCliExe -Arguments @('connect', 'COM999')
            if ($missingPortSmoke.ExitCode -ne 3) {
                throw "cserial connect COM999 exited with code $($missingPortSmoke.ExitCode) (expected 3). stderr: $($missingPortSmoke.Stderr.Trim())"
            }

            $badBaudSmoke = Invoke-CliSmokeProcess -ExePath $publishedCliExe -Arguments @('connect', 'COM999', '--baud', '10')
            if ($badBaudSmoke.ExitCode -ne 6) {
                throw "cserial connect COM999 --baud 10 exited with code $($badBaudSmoke.ExitCode) (expected 6). stderr: $($badBaudSmoke.Stderr.Trim())"
            }

            $appProcessCountAfter = Get-McpAppProcessCount
            if ($appProcessCountAfter -gt $appProcessCountBefore) {
                throw 'The published cserial.exe smoke spawned a ChingSerials.App process.'
            }

            Write-Host 'Published CLI smoke passed: --version 0, ls --json 0 (valid array), connect COM999 3, connect COM999 --baud 10 6, no GUI spawned.'
        }
        else {
            Write-Host 'ChingSerials.Cli project not present; skipping CLI staging and smoke tests.'
        }

        # --- v2.1 (M11): bundle footprint budget ---
        $totalBytes = (Get-ChildItem -Path $publishDir -Recurse -File | Measure-Object -Property Length -Sum).Sum
        $totalMegabytes = [math]::Round(($totalBytes / 1MB), 1)
        Write-Host "Published bundle footprint: $totalMegabytes MB uncompressed (budget: <= 280 MB)."
        if ($totalMegabytes -gt 280) {
            throw "Published bundle footprint $totalMegabytes MB exceeds the v2.1 budget of 280 MB."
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
        'M11' = 'FullyQualifiedName~Mcp|FullyQualifiedName~FrameOrigin|FullyQualifiedName~CommitDrain|FullyQualifiedName~DataFrameLayout|FullyQualifiedName~FrameQuery|FullyQualifiedName~TabArbiter|FullyQualifiedName~ArchitectureGuard|FullyQualifiedName~Localization'
        'M12' = 'FullyQualifiedName~Forwarding|FullyQualifiedName~ArchitectureGuard|FullyQualifiedName~Localization|FullyQualifiedName~UiStyleGuard'
        'M13' = 'FullyQualifiedName~ArchitectureGuard'
        'M14' = 'FullyQualifiedName~Updates|FullyQualifiedName~SettingsAndProfileStoreTests|FullyQualifiedName~StoragePathsTests|FullyQualifiedName~ArchitectureGuard|FullyQualifiedName~LocalizationGuard|FullyQualifiedName~UiStyleGuard'
    }
    Invoke-DocsAndHygieneCheck
    Invoke-BuildAndUnitGate -TestFilter $filterMap[$Milestone]
    if ($Milestone -in @('M0', 'M5', 'M6', 'M7', 'M8', 'M9', 'M10', 'M11', 'M12', 'M13', 'M14')) {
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
