<#
.SYNOPSIS
    Builds a Microsoft Store-ready MSIX package (.msix) and Partner Center upload bundle
    (.msixupload containing .msix + .appxsym) for Ching Serials.

.DESCRIPTION
    Renders a parameterized Package.appxmanifest from Package.appxmanifest.template, publishes
    ChingSerials.App with StorePackage=true (WindowsPackageType=MSIX) so Windows App SDK MSBuild
    targets harvest all WinRT InProcessServer registrations into AppxManifest.xml and index all
    Store visual assets + en-US/zh-CN resources into resources.pri, stages ChingSerials.Mcp.exe
    and cserial.exe with Core.dll SHA-256 parity verification, extracts .pdb files into .appxsym,
    and packs the final .msix and .msixupload via makeappx.exe.

.EXAMPLE
    pwsh packaging/msix/build-msix.ps1 -Version 2.3.0
    pwsh packaging/msix/build-msix.ps1 -Version 2.3.0 -IdentityName "Zuixi.ChingSerials" -Publisher "CN=..." -StoreProductId "9N..."
    pwsh packaging/msix/build-msix.ps1 -Version 2.3.0 -SelfSign
#>
[CmdletBinding()]
param(
    [string]$Version = '0.0.7',
    [int]$Revision = 0,
    [ValidateSet('x64')]
    [string]$Architecture = 'x64',
    [string]$IdentityName = 'wenqing-zhong.Ching-Serials',
    [string]$Publisher = 'CN=2EF60133-655B-499D-A464-F12173D60CF1',
    [string]$PublisherDisplayName = 'wenqing-zhong',
    [string]$DisplayName = 'Ching-Serials',
    [string]$StoreProductId = '9P1MBJD6RSV5',
    [string]$OutputDir = '',
    [switch]$SelfSign
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$env:MSBUILDDISABLENODEREUSE = '1'
$env:DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER = '1'

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$AppProj = Join-Path $RepoRoot 'src\ChingSerials.App\ChingSerials.App.csproj'
$McpProj = Join-Path $RepoRoot 'src\ChingSerials.Mcp\ChingSerials.Mcp.csproj'
$CliProj = Join-Path $RepoRoot 'src\ChingSerials.Cli\ChingSerials.Cli.csproj'
$ManifestTemplate = Join-Path $PSScriptRoot 'Package.appxmanifest.template'
$StoreAssetsSource = Join-Path $RepoRoot 'src\ChingSerials.App\Assets\Store'

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $RepoRoot 'dist'
}
New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null

# Convert SemVer (e.g. "2.3.0" or "2.3.0-rc.1") to MSIX 4-part version ("2.3.0.0").
# Partner Center requires the 4th segment to be 0 for Microsoft Store submissions.
if ($Version -notmatch '^v?(\d+)\.(\d+)\.(\d+)') {
    throw "Invalid Version '$Version'. Expected SemVer Major.Minor.Patch (e.g. 2.3.0)."
}
$major = [int]$Matches[1]
$minor = [int]$Matches[2]
$patch = [int]$Matches[3]
if ($major -gt 65535 -or $minor -gt 65535 -or $patch -gt 65535 -or $Revision -lt 0 -or $Revision -gt 65535) {
    throw "MSIX version components must be in range 0..65535."
}
$numericVersion = "$major.$minor.$patch"
$msixVersion = "$major.$minor.$patch.$Revision"
$rid = "win-$Architecture"

function Resolve-SdkTool {
    param([Parameter(Mandatory)][string]$ToolName)

    $nugetRoots = @()
    if ($env:NUGET_PACKAGES) { $nugetRoots += $env:NUGET_PACKAGES }
    $nugetRoots += (Join-Path $env:USERPROFILE '.nuget\packages')

    foreach ($root in $nugetRoots | Select-Object -Unique) {
        $buildToolsRoot = Join-Path $root 'microsoft.windows.sdk.buildtools'
        if (Test-Path $buildToolsRoot) {
            $match = Get-ChildItem -Path $buildToolsRoot -Recurse -Filter $ToolName -File -ErrorAction SilentlyContinue |
                Where-Object { $_.FullName -match '\\x64\\' } |
                Sort-Object FullName -Descending |
                Select-Object -First 1
            if ($match) { return $match.FullName }
        }
    }

    $kitsBin = "${env:ProgramFiles(x86)}\Windows Kits\10\bin"
    if (Test-Path $kitsBin) {
        $match = Get-ChildItem -Path $kitsBin -Recurse -Filter $ToolName -File -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -match '\\x64\\' } |
            Sort-Object FullName -Descending |
            Select-Object -First 1
        if ($match) { return $match.FullName }
    }

    throw "Could not locate Windows SDK tool '$ToolName'. Run 'dotnet restore' or install the Windows 10/11 SDK."
}

function Escape-XmlAttribute {
    param([Parameter(Mandatory)][string]$Value)
    return [System.Security.SecurityElement]::Escape($Value)
}

if (-not (Test-Path $StoreAssetsSource) -or @(Get-ChildItem $StoreAssetsSource -Filter '*.png').Count -lt 20) {
    throw "Store PNG assets are missing under '$StoreAssetsSource'. Run: pwsh packaging/msix/generate-store-assets.ps1"
}

$workRoot = Join-Path $env:TEMP ("ching-msix-" + [guid]::NewGuid().ToString('N'))
$stageDir = Join-Path $workRoot 'layout'
$mcpStageDir = Join-Path $workRoot 'mcp'
$cliStageDir = Join-Path $workRoot 'cli'
$symbolsDir = Join-Path $workRoot 'symbols'
$renderedManifestPath = Join-Path $workRoot 'Package.appxmanifest'

New-Item -ItemType Directory -Force -Path $stageDir, $mcpStageDir, $cliStageDir, $symbolsDir | Out-Null

try {
    Write-Host "==> [1/6] Rendering parameterized Package.appxmanifest (Version=$msixVersion, Identity=$IdentityName)..." -ForegroundColor Cyan
    $manifestXml = Get-Content -Path $ManifestTemplate -Raw -Encoding UTF8
    $manifestXml = $manifestXml.
        Replace('__PACKAGE_IDENTITY_NAME__', (Escape-XmlAttribute $IdentityName)).
        Replace('__PACKAGE_PUBLISHER__', (Escape-XmlAttribute $Publisher)).
        Replace('__PUBLISHER_DISPLAY_NAME__', (Escape-XmlAttribute $PublisherDisplayName)).
        Replace('__DISPLAY_NAME__', (Escape-XmlAttribute $DisplayName)).
        Replace('__PACKAGE_VERSION__', $msixVersion).
        Replace('__PROCESSOR_ARCH__', $Architecture)

    $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
    [System.IO.File]::WriteAllText($renderedManifestPath, $manifestXml, $utf8NoBom)

    Write-Host "==> [2/6] Publishing ChingSerials.App (StorePackage=true, WindowsPackageType=MSIX, $rid)..." -ForegroundColor Cyan
    $appPublishArgs = @(
        'publish', $AppProj,
        '-c', 'Release',
        '-r', $rid,
        '--self-contained',
        "-p:Platform=$Architecture",
        '-p:StorePackage=true',
        "-p:StoreManifestPath=$renderedManifestPath",
        '-p:AppxPackage=false',
        '-p:GenerateAppxPackageOnBuild=false',
        "-p:Version=$numericVersion",
        "-p:InformationalVersion=$Version",
        '-o', $stageDir,
        '--nologo'
    )
    if (-not [string]::IsNullOrWhiteSpace($StoreProductId)) {
        $appPublishArgs += "-p:StoreProductId=$StoreProductId"
    }
    & dotnet @appPublishArgs
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish ChingSerials.App (MSIX) failed (exit $LASTEXITCODE)." }

    $makeAppx = Resolve-SdkTool -ToolName 'makeappx.exe'
    Write-Host "Using makeappx: $makeAppx"

    # Locate the MSBuild-generated AppxManifest.xml (which includes harvested Windows App SDK WinRT registrations).
    $stagedManifestPath = Join-Path $stageDir 'AppxManifest.xml'
    if (-not (Test-Path $stagedManifestPath)) {
        $binManifest = Join-Path $RepoRoot "src\ChingSerials.App\bin\$Architecture\Release\net11.0-windows10.0.19041.0\$rid\AppxManifest.xml"
        if (-not (Test-Path $binManifest)) {
            throw "MSBuild did not emit AppxManifest.xml (checked '$stagedManifestPath' and '$binManifest')."
        }
        Copy-Item -Path $binManifest -Destination $stagedManifestPath -Force
    }

    # Sanity-check the MSBuild-generated AppxManifest.xml (Store languages, capabilities, aliases, and build metadata).
    $harvestedText = Get-Content -Path $stagedManifestPath -Raw -Encoding UTF8
    if (-not $harvestedText.Contains('runFullTrust')) {
        throw "AppxManifest.xml is missing required capability 'runFullTrust'."
    }
    if ($harvestedText.Contains('AppListEntry="none"')) {
        throw "AppxManifest.xml must not contain AppListEntry=`"none`" (Microsoft Partner Center rejects it as a headless app without a HeadlessAppBypass waiver)."
    }
    if (-not $harvestedText.Contains('ching-serials.exe')) {
        throw "AppxManifest.xml is missing expected AppExecutionAlias entry 'ching-serials.exe'."
    }
    if (-not ($harvestedText.Contains('EN-US') -or $harvestedText.Contains('en-US')) -or -not ($harvestedText.Contains('ZH-CN') -or $harvestedText.Contains('zh-CN'))) {
        throw "AppxManifest.xml is missing expected en-US / zh-CN <Resource> declarations."
    }
    if (-not (Test-Path (Join-Path $stageDir 'Microsoft.UI.Xaml.dll'))) {
        throw "Published MSIX layout is missing self-contained Microsoft.UI.Xaml.dll."
    }

    # Verify resources.pri contains both compiled XAML (.xbf) and indexed Store PNG visual assets.
    $priPath = Join-Path $stageDir 'resources.pri'
    if (-not (Test-Path $priPath)) {
        throw "Published MSIX layout is missing resources.pri."
    }
    $priAscii = [System.Text.Encoding]::ASCII.GetString([System.IO.File]::ReadAllBytes($priPath))
    if (-not ($priAscii.Contains('App.xbf') -and $priAscii.Contains('MainWindow.xbf'))) {
        throw "resources.pri is missing compiled XAML (.xbf) entries."
    }
    if (-not ($priAscii.Contains('StoreLogo') -and $priAscii.Contains('Square44x44Logo'))) {
        throw "resources.pri is missing Store visual asset entries."
    }

    Write-Host "==> [3/6] Staging ChingSerials.Mcp.exe and cserial.exe with Core.dll parity verification..." -ForegroundColor Cyan
    & dotnet publish $McpProj -c Release -r $rid --self-contained "-p:Platform=$Architecture" "-p:Version=$numericVersion" "-p:InformationalVersion=$Version" -o $mcpStageDir --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish ChingSerials.Mcp failed (exit $LASTEXITCODE)." }

    foreach ($artifact in @('ChingSerials.Mcp.exe', 'ChingSerials.Mcp.dll', 'ChingSerials.Mcp.deps.json', 'ChingSerials.Mcp.runtimeconfig.json', 'ChingSerials.Mcp.Protocol.dll')) {
        $src = Join-Path $mcpStageDir $artifact
        if (-not (Test-Path $src)) { throw "Missing MCP artifact '$artifact'." }
        Copy-Item -Path $src -Destination (Join-Path $stageDir $artifact) -Force
    }
    Get-ChildItem -Path $mcpStageDir -Filter '*.dll' -File | ForEach-Object {
        $dst = Join-Path $stageDir $_.Name
        if (-not (Test-Path $dst)) { Copy-Item -Path $_.FullName -Destination $dst -Force }
    }
    Get-ChildItem -Path $mcpStageDir -Filter '*.pdb' -File | ForEach-Object {
        Copy-Item -Path $_.FullName -Destination (Join-Path $symbolsDir $_.Name) -Force
    }

    & dotnet publish $CliProj -c Release -r $rid --self-contained "-p:Platform=$Architecture" "-p:Version=$numericVersion" "-p:InformationalVersion=$Version" -o $cliStageDir --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish ChingSerials.Cli failed (exit $LASTEXITCODE)." }

    foreach ($artifact in @('cserial.exe', 'cserial.dll', 'cserial.deps.json', 'cserial.runtimeconfig.json')) {
        $src = Join-Path $cliStageDir $artifact
        if (-not (Test-Path $src)) { throw "Missing CLI artifact '$artifact'." }
        Copy-Item -Path $src -Destination (Join-Path $stageDir $artifact) -Force
    }
    Get-ChildItem -Path $cliStageDir -Filter '*.dll' -File | ForEach-Object {
        $dst = Join-Path $stageDir $_.Name
        if (-not (Test-Path $dst)) { Copy-Item -Path $_.FullName -Destination $dst -Force }
    }
    Get-ChildItem -Path $cliStageDir -Filter '*.pdb' -File | ForEach-Object {
        Copy-Item -Path $_.FullName -Destination (Join-Path $symbolsDir $_.Name) -Force
    }

    # Core.dll SHA-256 parity check (Spec 13 §12)
    $appCoreHash = (Get-FileHash -Path (Join-Path $stageDir 'ChingSerials.Core.dll') -Algorithm SHA256).Hash
    $cliCoreHash = (Get-FileHash -Path (Join-Path $cliStageDir 'ChingSerials.Core.dll') -Algorithm SHA256).Hash
    if ($appCoreHash -ne $cliCoreHash) {
        throw "ChingSerials.Core.dll SHA-256 mismatch between App ($appCoreHash) and CLI ($cliCoreHash)."
    }

    Write-Host "==> [4/6] Extracting debug symbols (.pdb) into .appxsym and cleaning build-only metadata..." -ForegroundColor Cyan
    Get-ChildItem -Path $stageDir -Recurse -Filter '*.pdb' -File | ForEach-Object {
        $rel = $_.FullName.Substring($stageDir.Length + 1)
        $symTarget = Join-Path $symbolsDir $rel
        $symParent = Split-Path -Parent $symTarget
        New-Item -ItemType Directory -Force -Path $symParent | Out-Null
        Move-Item -Path $_.FullName -Destination $symTarget -Force
    }
    Get-ChildItem -Path $stageDir -Recurse -File | Where-Object {
        $_.Name -like 'ChingSerials.*.xml' -or $_.Extension -in @('.build.appxrecipe', '.pri.xml')
    } | Remove-Item -Force

    Write-Host "==> [5/6] Packing MSIX and Partner Center .msixupload bundle..." -ForegroundColor Cyan
    $baseName = "ChingSerials-$Version-$rid"
    $msixPath = Join-Path $OutputDir "$baseName.msix"
    $appxSymPath = Join-Path $workRoot "$baseName.appxsym"
    $msixUploadPath = Join-Path $OutputDir "$baseName.msixupload"

    foreach ($outFile in @($msixPath, $msixUploadPath)) {
        if (Test-Path $outFile) { Remove-Item -Force $outFile }
    }

    & $makeAppx pack /d $stageDir /p $msixPath /o
    if ($LASTEXITCODE -ne 0) { throw "makeappx.exe pack failed (exit $LASTEXITCODE)." }

    if ($SelfSign) {
        Write-Host "==> [5b/6] Signing MSIX with a local self-signed development certificate..." -ForegroundColor Cyan
        $signtool = Resolve-SdkTool -ToolName 'signtool.exe'
        $cert = Get-ChildItem Cert:\CurrentUser\My |
            Where-Object { $_.Subject -eq $Publisher -and $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date).AddDays(1) } |
            Sort-Object NotAfter -Descending |
            Select-Object -First 1

        if (-not $cert) {
            $cert = New-SelfSignedCertificate `
                -Type Custom `
                -Subject $Publisher `
                -KeyUsage DigitalSignature `
                -FriendlyName 'Ching Serials Local MSIX Dev Cert' `
                -CertStoreLocation 'Cert:\CurrentUser\My' `
                -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}')
            Write-Host "Created local dev certificate thumbprint: $($cert.Thumbprint)"
            Write-Host "To sideload locally, trust this cert in LocalMachine\TrustedPeople or CurrentUser\TrustedPeople before running Add-AppxPackage." -ForegroundColor Yellow
        }

        & $signtool sign /fd SHA256 /sha1 $cert.Thumbprint $msixPath
        if ($LASTEXITCODE -ne 0) { throw "signtool.exe failed (exit $LASTEXITCODE)." }
    }

    # Build .appxsym (ZIP of PDBs) and .msixupload (ZIP of .msix + .appxsym) for Microsoft Partner Center.
    $pdbFiles = @(Get-ChildItem -Path $symbolsDir -Recurse -File)
    $uploadItems = @($msixPath)
    if ($pdbFiles.Count -gt 0) {
        Compress-Archive -Path (Join-Path $symbolsDir '*') -DestinationPath $appxSymPath -CompressionLevel Optimal
        $uploadItems += $appxSymPath
    }
    Compress-Archive -Path $uploadItems -DestinationPath $msixUploadPath -CompressionLevel Optimal

    Write-Host "==> [6/6] Computing SHA-256 digests and summary..." -ForegroundColor Cyan
    $msixHash = (Get-FileHash -Path $msixPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $uploadHash = (Get-FileHash -Path $msixUploadPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $msixMb = [math]::Round(((Get-Item $msixPath).Length / 1MB), 1)
    $uploadMb = [math]::Round(((Get-Item $msixUploadPath).Length / 1MB), 1)

    Write-Host "Created: $msixPath ($msixMb MB, SHA256: $msixHash)" -ForegroundColor Green
    Write-Host "Created: $msixUploadPath ($uploadMb MB, SHA256: $uploadHash)" -ForegroundColor Green
    Write-Host "Manifest Identity: Name='$IdentityName', Publisher='$Publisher', Version='$msixVersion', Arch='$Architecture'"
}
finally {
    Remove-Item -Path $workRoot -Recurse -Force -ErrorAction SilentlyContinue
}
