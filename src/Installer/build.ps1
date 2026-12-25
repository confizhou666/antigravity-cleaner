# Build Antigravity Cleaner Windows x64 Setup installer (and optional portable standalone zip).
# Requires PowerShell 5.1/7 on Windows, .NET 10 SDK (unless -AppExe is supplied), and Inno Setup 6/7.
param(
    [string]$Compiler = '',
    [string]$AppExe = '',
    [string]$OutDir = '',
    [switch]$AlsoPortableZip
)
$ErrorActionPreference = 'Stop'

$root = (Resolve-Path "$PSScriptRoot\..\..").Path
$csproj = [xml](Get-Content "$root\src\AntigravityCleaner.csproj" -Raw)
$ver = ($csproj.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1).Trim()
if (-not $ver -or $ver -notmatch '^\d+\.\d+\.\d+$') { throw "Unexpected <Version> in src/AntigravityCleaner.csproj: '$ver'" }

function Resolve-Iscc([string]$Hint) {
    $candidates = @()
    if ($Hint) { $candidates += $Hint }
    $cmd = Get-Command 'ISCC.exe' -CommandType Application -ErrorAction SilentlyContinue
    if ($cmd) { $candidates += $cmd.Source }
    $candidates += @(
        'C:\Program Files (x86)\Inno Setup 7\ISCC.exe',
        'C:\Program Files\Inno Setup 7\ISCC.exe',
        'C:\Program Files (x86)\Inno Setup 6\ISCC.exe',
        'C:\Program Files\Inno Setup 6\ISCC.exe',
        "$env:LOCALAPPDATA\Programs\Inno Setup 7\ISCC.exe",
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
        "$root\cache\inno711\compiler\ISCC.exe"
    )
    foreach ($c in $candidates) {
        if ($c -and (Test-Path -LiteralPath $c)) { return (Resolve-Path -LiteralPath $c).Path }
    }
    throw 'Inno Setup compiler (ISCC.exe) not found. Pass -Compiler <path> or install Inno Setup 6/7.'
}

$iscc = Resolve-Iscc $Compiler
$stage = (New-Item -ItemType Directory -Path "$root\cache\setup-$ver" -Force).FullName
$releaseOut = if ($OutDir) {
    (New-Item -ItemType Directory -Path $OutDir -Force).FullName
} else {
    (New-Item -ItemType Directory -Path "$root\release\$ver" -Force).FullName
}

$stagedExe = "$stage\app\AntigravityCleaner.exe"
if ($AppExe) {
    if (-not (Test-Path -LiteralPath $AppExe)) { throw "Provided -AppExe does not exist: $AppExe" }
    New-Item -ItemType Directory -Path "$stage\app" -Force | Out-Null
    $resolvedAppExe = (Resolve-Path -LiteralPath $AppExe).Path
    if (-not [string]::Equals($resolvedAppExe, $stagedExe, [System.StringComparison]::OrdinalIgnoreCase)) {
        Copy-Item -LiteralPath $resolvedAppExe -Destination $stagedExe -Force
    }
} else {
    dotnet publish "$root\src\AntigravityCleaner.csproj" -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:TreatWarningsAsErrors=true `
        -p:UseSharedCompilation=false --artifacts-path "$stage\build" -o "$stage\app"
    if ($LASTEXITCODE) { throw 'Windows self-contained publish failed' }
}

$actualVer = (& $stagedExe --version 2>&1 | Out-String).Trim()
if ($LASTEXITCODE -ne 0 -or $actualVer -ne "AntigravityCleaner $ver") {
    throw "Published binary version mismatch: expected 'AntigravityCleaner $ver', got '$actualVer' (rc=$LASTEXITCODE)"
}

# Stage clean bilingual docs for both installed and portable distributions.
function Stage-Docs([string]$DestDir, [bool]$ForInstaller) {
    New-Item -ItemType Directory -Path "$DestDir\docs" -Force | Out-Null
    foreach ($name in 'QUICKSTART.md', 'QUICKSTART.zh-CN.md') {
        $doc = Get-Content "$root\docs\$name" -Raw -Encoding UTF8
        if ($ForInstaller) {
            $doc = $doc.Replace(
                'Unzip the release archive to any writable folder (do not extract into `Program Files`) and launch `AntigravityCleaner.exe`.',
                'Launch Antigravity Cleaner from the Start menu or Desktop shortcut.'
            )
            $doc = $doc.Replace(
                '把程序解压到任意可写目录（不要放到 `Program Files` 等只读目录），双击 `AntigravityCleaner.exe`。',
                '从开始菜单或桌面快捷方式打开 Antigravity Cleaner。'
            )
        }
        $doc = $doc -replace '\]\(((?:BUILD|TEST_VERIFICATION_RUNBOOK|SAFETY)[^)]*)\)', '](https://github.com/confizhou666/antigravity-cleaner/blob/main/docs/$1)'
        [System.IO.File]::WriteAllText("$DestDir\docs\$name", $doc, [System.Text.UTF8Encoding]::new($false))
    }

    $readmeText = if ($ForInstaller) {
@"
# Antigravity Cleaner $ver

Safe local storage cleaner for **Google Antigravity Desktop** and **AGY CLI** (Windows x64, self-contained, MIT License).

- **English Quick Start & Recovery**: [docs/QUICKSTART.md](docs/QUICKSTART.md)
- **简体中文快速入门与恢复指南**: [docs/QUICKSTART.zh-CN.md](docs/QUICKSTART.zh-CN.md)
- **License & Third-Party Notices**: [LICENSE](LICENSE) · [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)

First launch is strictly read-only. Uninstalling preserves your settings, keep list (``keep_ids.txt``), logs, and index backups.
"@
    } else {
@"
# Antigravity Cleaner $ver (Windows x64 Portable)

Safe local storage cleaner for **Google Antigravity Desktop** and **AGY CLI** (self-contained, no .NET install required, MIT License).

1. Extract this folder to any **user-writable** directory (avoid ``Program Files`` or read-only locations).
2. Double-click ``AntigravityCleaner.exe`` — the first scan is **strictly read-only** and deletes nothing.
3. Full guides: [English Quick Start](docs/QUICKSTART.md) · [简体中文快速入门](docs/QUICKSTART.zh-CN.md)
4. License & notices: [LICENSE](LICENSE) · [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)
"@
    }
    [System.IO.File]::WriteAllText("$DestDir\README.md", $readmeText.Trim() + "`n", [System.Text.UTF8Encoding]::new($false))
}

Stage-Docs -DestDir "$stage\installer-docs" -ForInstaller $true

# Extract the exact raw 256x256 PNG frame from src/app.ico so wizard artwork stays razor-sharp
# (System.Drawing.Icon(path, 256, 256) silently falls back to 128x128 on PNG-compressed ICO frames).
Add-Type -AssemblyName System.Drawing
$icoBytes = [System.IO.File]::ReadAllBytes("$root\src\app.ico")
$layerCount = [BitConverter]::ToUInt16($icoBytes, 4)
$pngBytes = $null
for ($i = 0; $i -lt $layerCount; $i++) {
    $off = 6 + $i * 16
    $w = $icoBytes[$off]
    $h = $icoBytes[$off + 1]
    $sz = [BitConverter]::ToInt32($icoBytes, $off + 8)
    $imgOff = [BitConverter]::ToInt32($icoBytes, $off + 12)
    if ($w -eq 0 -and $h -eq 0 -and $sz -gt 8 -and $icoBytes[$imgOff] -eq 0x89 -and $icoBytes[$imgOff + 1] -eq 0x50) {
        $pngBytes = New-Object byte[] $sz
        [Array]::Copy($icoBytes, $imgOff, $pngBytes, 0, $sz)
        break
    }
}
if (-not $pngBytes) { throw '256x256 PNG layer not found inside src/app.ico' }

$ms = [System.IO.MemoryStream]::new($pngBytes)
$logo256 = [Drawing.Bitmap]::new($ms)
try {
    # WizardSmallImageFile: crisp 110x110 (55x55 @ 200% DPI) downsampled from raw 256x256
    $small = [Drawing.Bitmap]::new(110, 110, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
    try {
        $gs = [Drawing.Graphics]::FromImage($small)
        $gs.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::HighQuality
        $gs.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
        $gs.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        $gs.CompositingQuality = [Drawing.Drawing2D.CompositingQuality]::HighQuality
        $gs.Clear([Drawing.Color]::Transparent)
        $gs.DrawImage($logo256, 3, 3, 104, 104)
        $gs.Dispose()
        $small.Save("$stage\logo.png", [Drawing.Imaging.ImageFormat]::Png)
    } finally { $small.Dispose() }

    # WizardImageFile: 328x628 (164x314 @ 200% DPI) dithered Slate-Obsidian + smooth Gaussian Sapphire halo
    # (ordered 4x4 Bayer dithering eliminates 8-bit Mach banding and circular edge rims).
    $panel = [Drawing.Bitmap]::new(328, 628, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
    try {
        $rect = [Drawing.Rectangle]::new(0, 0, 328, 628)
        $bd = $panel.LockBits($rect, [Drawing.Imaging.ImageLockMode]::WriteOnly, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
        try {
            $stride = $bd.Stride
            $buf = New-Object byte[] ($stride * 628)
            $bayer = @(0,8,2,10, 12,4,14,6, 3,11,1,9, 15,7,13,5)
            $cx = 164.0; $cy = 294.0; $invTwoSig2 = 1.0 / (2.0 * 96.0 * 96.0)
            for ($y = 0; $y -lt 628; $y++) {
                $t = $y / 627.0
                $baseR = 16.0 - 7.0 * $t
                $baseG = 24.0 - 10.0 * $t
                $baseB = 40.0 - 14.0 * $t
                $dy = $y - $cy; $dy2 = $dy * $dy
                $rowOff = $y * $stride
                $by = ($y -band 3) * 4
                for ($x = 0; $x -lt 328; $x++) {
                    $dx = $x - $cx
                    $glow = [Math]::Exp(-($dx * $dx + $dy2) * $invTwoSig2) * 0.22
                    $d = ($bayer[$by + ($x -band 3)] / 16.0 - 0.5) * 1.15
                    $r = [int][Math]::Round($baseR + (59.0 - $baseR) * $glow + $d)
                    $gCol = [int][Math]::Round($baseG + (130.0 - $baseG) * $glow + $d)
                    $b = [int][Math]::Round($baseB + (246.0 - $baseB) * $glow + $d)
                    if ($x -eq 327) { $r = 44; $gCol = 54; $b = 72 }
                    if ($r -lt 0) { $r = 0 } elseif ($r -gt 255) { $r = 255 }
                    if ($gCol -lt 0) { $gCol = 0 } elseif ($gCol -gt 255) { $gCol = 255 }
                    if ($b -lt 0) { $b = 0 } elseif ($b -gt 255) { $b = 255 }
                    $idx = $rowOff + $x * 4
                    $buf[$idx] = [byte]$b
                    $buf[$idx + 1] = [byte]$gCol
                    $buf[$idx + 2] = [byte]$r
                    $buf[$idx + 3] = 255
                }
            }
            [System.Runtime.InteropServices.Marshal]::Copy($buf, 0, $bd.Scan0, $buf.Length)
        } finally { $panel.UnlockBits($bd) }

        $g = [Drawing.Graphics]::FromImage($panel)
        $g.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::HighQuality
        $g.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
        $g.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        $g.CompositingQuality = [Drawing.Drawing2D.CompositingQuality]::HighQuality
        $g.DrawImage($logo256, 52, 184, 224, 224)
        $g.Dispose()
        $panel.Save("$stage\welcome.png", [Drawing.Imaging.ImageFormat]::Png)
    } finally { $panel.Dispose() }
} finally {
    $logo256.Dispose()
    $ms.Dispose()
}

& $iscc /Qp "/DAppVersion=$ver" "/DStage=$stage" "/DOutDir=$releaseOut" "$PSScriptRoot\setup.iss"
if ($LASTEXITCODE) { throw 'Inno Setup compilation failed' }

$setupPath = "$releaseOut\AntigravityCleaner-$ver-Setup.exe"
Write-Host "Built installer: $setupPath ($((Get-Item $setupPath).Length) bytes)"

if ($AlsoPortableZip) {
    $portStage = "$stage\portable"
    if (Test-Path -LiteralPath $portStage) { Remove-Item -LiteralPath $portStage -Recurse -Force }
    New-Item -ItemType Directory -Path $portStage -Force | Out-Null
    Copy-Item -LiteralPath $stagedExe -Destination "$portStage\AntigravityCleaner.exe" -Force
    Copy-Item -LiteralPath "$root\LICENSE" -Destination "$portStage\LICENSE" -Force
    Copy-Item -LiteralPath "$root\THIRD_PARTY_NOTICES.md" -Destination "$portStage\THIRD_PARTY_NOTICES.md" -Force
    Stage-Docs -DestDir $portStage -ForInstaller $false

    $zipPath = "$releaseOut\AntigravityCleaner-$ver-win-x64-standalone.zip"
    if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
    Compress-Archive -Path "$portStage\*" -DestinationPath $zipPath -CompressionLevel Optimal
    Write-Host "Built portable zip: $zipPath ($((Get-Item $zipPath).Length) bytes)"
}
