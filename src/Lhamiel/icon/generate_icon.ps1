# .NETを使用してPNGファイルからICOファイルを生成するスクリプト

# 検証済みの作業対象だけを標準APIで削除する。
function Remove-LocalWorkItem {
    param([string[]]$LiteralPath, [string]$AllowedRoot, [switch]$IgnoreMissing, [switch]$AllowLeafJunction)
    if ([string]::IsNullOrWhiteSpace($AllowedRoot) -or -not [IO.Path]::IsPathRooted($AllowedRoot)) { throw 'Cleanup root must be absolute.' }
    $boundary = [IO.Path]::GetFullPath($AllowedRoot).TrimEnd('\','/') + [IO.Path]::DirectorySeparatorChar
    foreach ($target in $LiteralPath) {
        if ([string]::IsNullOrWhiteSpace($target) -or -not [IO.Path]::IsPathRooted($target)) { throw 'Cleanup target must be absolute.' }
        $resolved = [IO.Path]::GetFullPath($target)
        if (-not $resolved.StartsWith($boundary, [StringComparison]::OrdinalIgnoreCase)) { throw 'Cleanup target is outside the allowed root.' }
        $ancestor = $resolved
        while ($ancestor) {
            if (Test-Path -LiteralPath $ancestor) {
                $item = Get-Item -LiteralPath $ancestor -Force -ErrorAction Stop
                if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -and -not ($AllowLeafJunction -and $ancestor -eq $resolved -and $item.LinkType -eq 'Junction')) { throw 'Cleanup path contains a reparse point.' }
            }
            $ancestor = Split-Path $ancestor -Parent
        }
        if (-not (Test-Path -LiteralPath $resolved)) { if ($IgnoreMissing) { continue }; throw "Cleanup target is missing: $resolved" }
        $item = Get-Item -LiteralPath $resolved -Force -ErrorAction Stop
        $leafLink = [bool]($item.Attributes -band [IO.FileAttributes]::ReparsePoint)
        if ($item.PSIsContainer -and -not $leafLink) {
            if (@(Get-ChildItem -LiteralPath $resolved -Recurse -Force -ErrorAction Stop | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }).Count) { throw 'Cleanup directory contains a reparse point.' }
        }
        Remove-Item -LiteralPath $resolved -Recurse:($item.PSIsContainer -and -not $leafLink) -Force -ErrorAction Stop
        if (Test-Path -LiteralPath $resolved) { throw "Cleanup target remains: $resolved" }
    }
}

Add-Type -AssemblyName System.Drawing

$sizes = @(16, 24, 32, 48, 256)

function Create-IconFromPng {
    <#
    .SYNOPSIS
    PNGファイルからマルチサイズのICOファイルを生成します。
    #>
    param(
        # [string] PNGファイルのパス
        [string]$PngPath,
        # [string] 出力するICOファイルのパス
        [string]$OutputIcoPath
    )

    # PNGファイルの存在確認
    if (-not (Test-Path $PngPath)) {
        Write-Host "ERROR: PNGファイルが見つかりません: $PngPath" -ForegroundColor Red
        return $false
    }

    Write-Host "Processing: $PngPath -> $OutputIcoPath"

    # リソース管理用の変数初期化
    $sourceImage = $null
    $baseBitmap = $null
    $resizedBitmaps = @()
    $icoFileStream = $null
    $binaryWriter = $null

    try {
        # ソース画像の読み込み
        $sourceImage = [System.Drawing.Image]::FromFile($PngPath)
        $baseBitmap = New-Object System.Drawing.Bitmap($sourceImage)
        
        # PNGデータのキャッシュ
        $pngDataCache = @{}

        # 各サイズのリサイズ画像生成とPNGデータ変換
        foreach ($size in $sizes) {
            # 新しいビットマップの作成
            $resizedBitmap = New-Object System.Drawing.Bitmap($size, $size)
            $resizedBitmaps += $resizedBitmap
            
            # グラフィックスオブジェクトの生成と描画
            $graphics = [System.Drawing.Graphics]::FromImage($resizedBitmap)
            try {
                $graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
                $graphics.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
                $graphics.Clear([System.Drawing.Color]::Transparent)
                $graphics.DrawImage($baseBitmap, 0, 0, $size, $size)
            }
            finally {
                # グラフィックスリソースの解放
                if ($null -ne $graphics) { $graphics.Dispose() }
            }

            # メモリストリームを使用してPNG形式に変換しキャッシュ
            $memoryStream = New-Object System.IO.MemoryStream
            try {
                $resizedBitmap.Save($memoryStream, [System.Drawing.Imaging.ImageFormat]::Png)
                $pngDataCache[$size] = $memoryStream.ToArray()
            }
            finally {
                # ストリームの解放
                if ($null -ne $memoryStream) { $memoryStream.Dispose() }
            }
        }

        # ICOファイルの作成（一時ファイルに書き、完了後に置換して使用中ファイルの部分更新を防ぐ）
        $tempIcoPath = "$OutputIcoPath.tmp"
        $icoFileStream = [System.IO.File]::Create($tempIcoPath)
        $binaryWriter = New-Object System.IO.BinaryWriter($icoFileStream)

        # ICOヘッダーの書き込み
        # 予約済み(2bytes: 0), タイプ(2bytes: 1=Icon), 画像数(2bytes)
        $binaryWriter.Write([byte]0); $binaryWriter.Write([byte]0)
        $binaryWriter.Write([byte]1); $binaryWriter.Write([byte]0)
        $binaryWriter.Write([System.Int16]$sizes.Count)

        # ディレクトリエントリの計算と書き込み
        # ヘッダー(6bytes) + エントリ(16bytes * 画像数)
        $dataOffset = 6 + (16 * $sizes.Count)
        foreach ($size in $sizes) {
            $pngData = $pngDataCache[$size]
            # 256pxの場合は0として記録
            $dim = if ($size -eq 256) { [byte]0 } else { [byte]$size }

            # 幅(1byte), 高さ(1byte), カラーパレット(1byte: 0), 予約済み(1byte: 0)
            $binaryWriter.Write($dim); $binaryWriter.Write($dim)
            $binaryWriter.Write([byte]0); $binaryWriter.Write([byte]0)
            # カラープレーン(2bytes: 1), ビット深度(2bytes: 32)
            $binaryWriter.Write([System.Int16]1); $binaryWriter.Write([System.Int16]32)
            # データサイズ(4bytes)
            $binaryWriter.Write([System.Int32]$pngData.Length)
            # データオフセット(4bytes)
            $binaryWriter.Write([System.Int32]$dataOffset)
            
            $dataOffset += $pngData.Length
        }

        # PNG画像データの書き込み
        foreach ($size in $sizes) {
            $binaryWriter.Write($pngDataCache[$size])
        }

        $binaryWriter.Flush()
        $icoFileStream.Flush()
        if ($null -ne $binaryWriter) { $binaryWriter.Close() }
        if ($null -ne $icoFileStream) { $icoFileStream.Close() }
        $binaryWriter = $null
        $icoFileStream = $null

        if (Test-Path $OutputIcoPath) {
            [System.IO.File]::Replace($tempIcoPath, $OutputIcoPath, "$OutputIcoPath.bak")
            if (Test-Path -LiteralPath "$OutputIcoPath.bak") {
                Remove-LocalWorkItem -LiteralPath ([IO.Path]::GetFullPath("$OutputIcoPath.bak")) -AllowedRoot $PSScriptRoot
            }
        } else {
            Move-Item -Path $tempIcoPath -Destination $OutputIcoPath -Force
        }

        Write-Host "✓ Successfully created: $OutputIcoPath with sizes: $($sizes -join ', ')" -ForegroundColor Green
        return $true
    }
    catch {
        Write-Host "ERROR: $($_.Exception.Message)" -ForegroundColor Red
        return $false
    }
    finally {
        # すべてのリソースを確実に解放（try内で既にClose済みの場合はスキップ）
        if ($null -ne $binaryWriter) { try { $binaryWriter.Close() } catch { } }
        if ($null -ne $icoFileStream) { try { $icoFileStream.Close() } catch { } }
        foreach ($bmp in $resizedBitmaps) {
            if ($null -ne $bmp) { try { $bmp.Dispose() } catch { } }
        }
        if ($null -ne $baseBitmap) { try { $baseBitmap.Dispose() } catch { } }
        if ($null -ne $sourceImage) { try { $sourceImage.Dispose() } catch { } }
    }
}

$scriptDir = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }

if (-not $scriptDir) {
    Write-Host "ERROR: スクリプトディレクトリを確認できません" -ForegroundColor Red
    exit 1
}

$allSuccess = $true

$iconDefinitions = @(
    @{ Png = "app_icon.png"; Ico = "app.ico" },
    @{ Png = "app_icon_classic.png"; Ico = "app_classic.ico" },
    @{ Png = "app_icon_crystal.png"; Ico = "app_crystal.ico" },
    @{ Png = "app_icon_legacy.png"; Ico = "app_legacy.ico" },
    @{ Png = "app_icon_prism.png"; Ico = "app_prism.ico" },
    @{ Png = "file_folder_icon.png"; Ico = "file_folder.ico" },
    @{ Png = "file_cute_icon.png"; Ico = "file_cute.ico" },
    @{ Png = "file_ice_icon.png"; Ico = "file_ice.ico" },
    @{ Png = "file_ice_cube_icon.png"; Ico = "file_ice_cube.ico" },
    @{ Png = "file_leather_icon.png"; Ico = "file_leather.ico" }
)

foreach ($definition in $iconDefinitions) {
    $pngPath = Join-Path -Path $scriptDir -ChildPath $definition.Png
    $icoPath = Join-Path -Path $scriptDir -ChildPath $definition.Ico

    if (Test-Path $pngPath) {
        $success = Create-IconFromPng -PngPath $pngPath -OutputIcoPath $icoPath
        if (-not $success) { $allSuccess = $false }
    } else {
        Write-Host "WARNING: PNGファイルが見つかりません: $pngPath" -ForegroundColor Yellow
        $allSuccess = $false
    }
}

# sparse MSIX（右クリックメニュー用）へ同梱するロゴ画像を MRT 修飾付きで生成する。
# Windows 11 の新しい右クリックメニューはパッケージ内の画像だけを解決すると推定されるため、
# マニフェストの参照 Assets\Lhamiel\app_icon.png に対応する変種をパッケージ側へ事前生成して置く。
function New-PackageLogoSet {
    param([string]$SourcePng, [string]$OutputDirectory)

    New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
    $targets = [ordered]@{ 'app_icon.png' = 256; 'app_icon.scale-100.png' = 150; 'app_icon.scale-200.png' = 300 }
    foreach ($size in 16, 24, 32, 48, 256) {
        $targets["app_icon.targetsize-$size.png"] = $size
        $targets["app_icon.targetsize-${size}_altform-unplated.png"] = $size
    }

    $source = [System.Drawing.Image]::FromFile($SourcePng)
    try {
        foreach ($entry in $targets.GetEnumerator()) {
            $size = [int]$entry.Value
            $bitmap = New-Object System.Drawing.Bitmap($size, $size)
            try {
                $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
                try {
                    $graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
                    $graphics.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
                    $graphics.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
                    $graphics.Clear([System.Drawing.Color]::Transparent)
                    $graphics.DrawImage($source, 0, 0, $size, $size)
                } finally { $graphics.Dispose() }
                $bitmap.Save((Join-Path $OutputDirectory $entry.Key), [System.Drawing.Imaging.ImageFormat]::Png)
            } finally { $bitmap.Dispose() }
        }
        Write-Host "✓ Package logos: $OutputDirectory ($($targets.Count) files)" -ForegroundColor Green
        return $true
    } catch {
        Write-Host "ERROR: $($_.Exception.Message)" -ForegroundColor Red
        return $false
    } finally { $source.Dispose() }
}

$packageLogoDirectory = Join-Path $scriptDir '..\..\Lhamiel.ShellExtension\Package\Assets\Lhamiel'
if (-not (New-PackageLogoSet -SourcePng (Join-Path $scriptDir 'app_icon.png') -OutputDirectory ([IO.Path]::GetFullPath($packageLogoDirectory)))) {
    $allSuccess = $false
}

if ($allSuccess) {
    Write-Host "`nIcon generation completed successfully!" -ForegroundColor Green
} else {
    Write-Host "`nIcon generation completed with some warnings." -ForegroundColor Yellow
    exit 1
}
