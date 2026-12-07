<#
.SYNOPSIS
    Generates Microsoft Store MSIX visual assets and Partner Center listing icons
    from the canonical Ching Serials vector brand mark (docs/assets/logo.svg).

.DESCRIPTION
    Renders supersampled vector PNG assets using .NET System.Drawing (GDI+) with zero
    external tool dependencies. Produces all required MSIX MRT scale and targetsize
    variants (including unplated and lightunplated taskbar icons) in
    src/ChingSerials.App/Assets/Store/ plus high-resolution Partner Center listing logos
    in packaging/msix/store-listing/.

.EXAMPLE
    pwsh packaging/msix/generate-store-assets.ps1
#>
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.Drawing

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$StoreAssetsDir = Join-Path $RepoRoot 'src\ChingSerials.App\Assets\Store'
$ListingAssetsDir = Join-Path $PSScriptRoot 'store-listing'

New-Item -ItemType Directory -Force -Path $StoreAssetsDir | Out-Null
New-Item -ItemType Directory -Force -Path $ListingAssetsDir | Out-Null

function New-RoundedRectPath {
    param(
        [float]$X,
        [float]$Y,
        [float]$Width,
        [float]$Height,
        [float]$Radius
    )

    $path = [System.Drawing.Drawing2D.GraphicsPath]::new()
    $d = [math]::Min($Radius * 2.0, [math]::Min($Width, $Height))
    if ($d -le 0.01) {
        $path.AddRectangle([System.Drawing.RectangleF]::new($X, $Y, $Width, $Height))
        return $path
    }

    $path.AddArc($X, $Y, $d, $d, 180, 90)
    $path.AddArc($X + $Width - $d, $Y, $d, $d, 270, 90)
    $path.AddArc($X + $Width - $d, $Y + $Height - $d, $d, $d, 0, 90)
    $path.AddArc($X, $Y + $Height - $d, $d, $d, 90, 90)
    $path.CloseFigure()
    return $path
}

function Draw-BrandMark {
    param(
        [Parameter(Mandatory)][System.Drawing.Graphics]$Graphics,
        [float]$OriginX,
        [float]$OriginY,
        [float]$DrawSize
    )

    # Canonical logo geometry spans [16..240] (224x224) inside a 256x256 viewBox.
    # Map [16..240] cleanly onto [OriginX..OriginX+DrawSize].
    $scale = $DrawSize / 224.0
    $offsetX = $OriginX - (16.0 * $scale)
    $offsetY = $OriginY - (16.0 * $scale)

    $state = $Graphics.Save()
    try {
        $Graphics.TranslateTransform($offsetX, $offsetY)
        $Graphics.ScaleTransform($scale, $scale)

        # Outer squircle with diagonal blue -> teal gradient
        $outerPath = New-RoundedRectPath -X 16 -Y 16 -Width 224 -Height 224 -Radius 56
        try {
            $bgBrush = [System.Drawing.Drawing2D.LinearGradientBrush]::new(
                [System.Drawing.PointF]::new(16, 16),
                [System.Drawing.PointF]::new(240, 240),
                [System.Drawing.Color]::FromArgb(255, 14, 99, 186),
                [System.Drawing.Color]::FromArgb(255, 1, 163, 151)
            )
            try {
                $blend = [System.Drawing.Drawing2D.ColorBlend]::new(3)
                $blend.Colors = @(
                    [System.Drawing.Color]::FromArgb(255, 14, 99, 186),
                    [System.Drawing.Color]::FromArgb(255, 8, 125, 170),
                    [System.Drawing.Color]::FromArgb(255, 1, 163, 151)
                )
                $blend.Positions = @(0.0, 0.5, 1.0)
                $bgBrush.InterpolationColors = $blend
                $Graphics.FillPath($bgBrush, $outerPath)
            }
            finally {
                $bgBrush.Dispose()
            }

            $insetPath = New-RoundedRectPath -X 18 -Y 18 -Width 220 -Height 220 -Radius 54
            $rimPen = [System.Drawing.Pen]::new([System.Drawing.Color]::FromArgb(110, 125, 200, 228), 3.5)
            try {
                $Graphics.DrawPath($rimPen, $insetPath)
            }
            finally {
                $rimPen.Dispose()
                $insetPath.Dispose()
            }
        }
        finally {
            $outerPath.Dispose()
        }

        # Header indicator dots (mint + soft pale blue)
        $dot1Brush = [System.Drawing.SolidBrush]::new([System.Drawing.Color]::FromArgb(255, 113, 236, 210))
        $dot2Brush = [System.Drawing.SolidBrush]::new([System.Drawing.Color]::FromArgb(255, 182, 219, 228))
        try {
            $r = 7.8
            $Graphics.FillEllipse($dot1Brush, [float](180.0 - $r), [float](44.0 - $r), [float]($r * 2.0), [float]($r * 2.0))
            $Graphics.FillEllipse($dot2Brush, [float](205.0 - $r), [float](44.0 - $r), [float]($r * 2.0), [float]($r * 2.0))
        }
        finally {
            $dot1Brush.Dispose()
            $dot2Brush.Dispose()
        }

        # Dark terminal viewport
        $screenPath = New-RoundedRectPath -X 41 -Y 64 -Width 174 -Height 128 -Radius 24
        try {
            $screenBrush = [System.Drawing.Drawing2D.LinearGradientBrush]::new(
                [System.Drawing.PointF]::new(128, 64),
                [System.Drawing.PointF]::new(128, 192),
                [System.Drawing.Color]::FromArgb(255, 11, 32, 52),
                [System.Drawing.Color]::FromArgb(255, 11, 36, 51)
            )
            try {
                $Graphics.FillPath($screenBrush, $screenPath)
            }
            finally {
                $screenBrush.Dispose()
            }
        }
        finally {
            $screenPath.Dispose()
        }

        # Prompt chevron '>'
        $chevronPen = [System.Drawing.Pen]::new([System.Drawing.Color]::FromArgb(255, 244, 249, 255), 16.0)
        $chevronPen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
        $chevronPen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
        $chevronPen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
        try {
            $chevronPoints = [System.Drawing.PointF[]]@(
                [System.Drawing.PointF]::new(69, 95),
                [System.Drawing.PointF]::new(101, 128),
                [System.Drawing.PointF]::new(69, 161)
            )
            $Graphics.DrawLines($chevronPen, $chevronPoints)
        }
        finally {
            $chevronPen.Dispose()
        }

        # Serial square-wave pulse
        $wavePen = [System.Drawing.Pen]::new([System.Drawing.Color]::FromArgb(255, 72, 236, 198), 16.0)
        $wavePen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
        $wavePen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
        $wavePen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
        try {
            $wavePoints = [System.Drawing.PointF[]]@(
                [System.Drawing.PointF]::new(117, 148),
                [System.Drawing.PointF]::new(132, 148),
                [System.Drawing.PointF]::new(142, 100),
                [System.Drawing.PointF]::new(164, 100),
                [System.Drawing.PointF]::new(174, 148),
                [System.Drawing.PointF]::new(189, 148)
            )
            $Graphics.DrawLines($wavePen, $wavePoints)
        }
        finally {
            $wavePen.Dispose()
        }
    }
    finally {
        $Graphics.Restore($state)
    }
}

function Write-AssetPng {
    param(
        [Parameter(Mandatory)][string]$OutputPath,
        [Parameter(Mandatory)][int]$Width,
        [Parameter(Mandatory)][int]$Height,
        [double]$FillRatio = 0.88
    )

    # Supersample small icons (<= 256px) at 4x for crisp sub-pixel antialiasing down to 16x16.
    $ssFactor = if ([math]::Max($Width, $Height) -le 256) { 4 } else { 2 }
    $ssWidth = $Width * $ssFactor
    $ssHeight = $Height * $ssFactor

    $ssBitmap = [System.Drawing.Bitmap]::new($ssWidth, $ssHeight, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    try {
        $g = [System.Drawing.Graphics]::FromImage($ssBitmap)
        try {
            $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
            $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
            $g.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
            $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
            $g.Clear([System.Drawing.Color]::Transparent)

            $minDim = [math]::Min($ssWidth, $ssHeight)
            $markSize = [float]($minDim * $FillRatio)
            $originX = [float](($ssWidth - $markSize) / 2.0)
            $originY = [float](($ssHeight - $markSize) / 2.0)
            Draw-BrandMark -Graphics $g -OriginX $originX -OriginY $originY -DrawSize $markSize
        }
        finally {
            $g.Dispose()
        }

        $outBitmap = [System.Drawing.Bitmap]::new($Width, $Height, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
        try {
            $og = [System.Drawing.Graphics]::FromImage($outBitmap)
            try {
                $og.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
                $og.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
                $og.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
                $og.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
                $og.Clear([System.Drawing.Color]::Transparent)
                $og.DrawImage($ssBitmap, 0, 0, $Width, $Height)
            }
            finally {
                $og.Dispose()
            }

            $outBitmap.Save($OutputPath, [System.Drawing.Imaging.ImageFormat]::Png)
        }
        finally {
            $outBitmap.Dispose()
        }
    }
    finally {
        $ssBitmap.Dispose()
    }
}

$generatedCount = 0

# 1. StoreLogo (50x50 base, scale-100..400)
$storeLogoScales = @(
    @{ Scale = 100; Size = 50 },
    @{ Scale = 125; Size = 63 },
    @{ Scale = 150; Size = 75 },
    @{ Scale = 200; Size = 100 },
    @{ Scale = 400; Size = 200 }
)
foreach ($entry in $storeLogoScales) {
    $path = Join-Path $StoreAssetsDir "StoreLogo.scale-$($entry.Scale).png"
    Write-AssetPng -OutputPath $path -Width $entry.Size -Height $entry.Size -FillRatio 0.90
    $generatedCount++
}

# 2. Square44x44Logo (scale-100..400 for plated tile contexts)
$sq44Scales = @(
    @{ Scale = 100; Size = 44 },
    @{ Scale = 125; Size = 55 },
    @{ Scale = 150; Size = 66 },
    @{ Scale = 200; Size = 88 },
    @{ Scale = 400; Size = 176 }
)
foreach ($entry in $sq44Scales) {
    $path = Join-Path $StoreAssetsDir "Square44x44Logo.scale-$($entry.Scale).png"
    Write-AssetPng -OutputPath $path -Width $entry.Size -Height $entry.Size -FillRatio 0.88
    $generatedCount++
}

# 3. Square44x44Logo targetsize variants (standard + unplated + lightunplated for Win11 taskbar & Start)
$targetSizes = @(16, 24, 32, 48, 256)
$targetForms = @('', '_altform-unplated', '_altform-lightunplated')
foreach ($size in $targetSizes) {
    $fill = if ($size -le 24) { 0.94 } else { 0.92 }
    foreach ($form in $targetForms) {
        $path = Join-Path $StoreAssetsDir "Square44x44Logo.targetsize-$size$form.png"
        Write-AssetPng -OutputPath $path -Width $size -Height $size -FillRatio $fill
        $generatedCount++
    }
}

# 4. Square71x71Logo (small tile)
$sq71Scales = @(
    @{ Scale = 100; Size = 71 },
    @{ Scale = 125; Size = 89 },
    @{ Scale = 150; Size = 107 },
    @{ Scale = 200; Size = 142 },
    @{ Scale = 400; Size = 284 }
)
foreach ($entry in $sq71Scales) {
    $path = Join-Path $StoreAssetsDir "Square71x71Logo.scale-$($entry.Scale).png"
    Write-AssetPng -OutputPath $path -Width $entry.Size -Height $entry.Size -FillRatio 0.66
    $generatedCount++
}

# 5. Square150x150Logo (medium tile)
$sq150Scales = @(
    @{ Scale = 100; Size = 150 },
    @{ Scale = 125; Size = 188 },
    @{ Scale = 150; Size = 225 },
    @{ Scale = 200; Size = 300 },
    @{ Scale = 400; Size = 600 }
)
foreach ($entry in $sq150Scales) {
    $path = Join-Path $StoreAssetsDir "Square150x150Logo.scale-$($entry.Scale).png"
    Write-AssetPng -OutputPath $path -Width $entry.Size -Height $entry.Size -FillRatio 0.58
    $generatedCount++
}

# 6. Wide310x150Logo (wide tile)
$wideScales = @(
    @{ Scale = 100; W = 310; H = 150 },
    @{ Scale = 125; W = 388; H = 188 },
    @{ Scale = 150; W = 465; H = 225 },
    @{ Scale = 200; W = 620; H = 300 },
    @{ Scale = 400; W = 1240; H = 600 }
)
foreach ($entry in $wideScales) {
    $path = Join-Path $StoreAssetsDir "Wide310x150Logo.scale-$($entry.Scale).png"
    Write-AssetPng -OutputPath $path -Width $entry.W -Height $entry.H -FillRatio 0.58
    $generatedCount++
}

# 7. Square310x310Logo (large tile)
$sq310Scales = @(
    @{ Scale = 100; Size = 310 },
    @{ Scale = 125; Size = 388 },
    @{ Scale = 150; Size = 465 },
    @{ Scale = 200; Size = 620 },
    @{ Scale = 400; Size = 1240 }
)
foreach ($entry in $sq310Scales) {
    $path = Join-Path $StoreAssetsDir "Square310x310Logo.scale-$($entry.Scale).png"
    Write-AssetPng -OutputPath $path -Width $entry.Size -Height $entry.Size -FillRatio 0.48
    $generatedCount++
}

# 8. Partner Center store listing master icons (300x300 required tile, 1080x1080 1:1 Box art, 1024x1024 master)
Write-AssetPng -OutputPath (Join-Path $ListingAssetsDir 'StoreListingLogo-300x300.png') -Width 300 -Height 300 -FillRatio 0.88
Write-AssetPng -OutputPath (Join-Path $ListingAssetsDir 'BoxArt-1080x1080.png') -Width 1080 -Height 1080 -FillRatio 0.72
Write-AssetPng -OutputPath (Join-Path $ListingAssetsDir 'AppIcon-1024x1024.png') -Width 1024 -Height 1024 -FillRatio 0.88
$generatedCount += 3

$totalKb = [math]::Round(((Get-ChildItem $StoreAssetsDir -File | Measure-Object -Property Length -Sum).Sum / 1KB), 1)
Write-Host "Generated $generatedCount PNG assets ($totalKb KB total in Assets/Store)."
