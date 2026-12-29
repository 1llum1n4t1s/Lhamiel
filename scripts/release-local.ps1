[CmdletBinding()]
param(
    [switch]$SkipUpload,
    [switch]$ReusePublish,
    [switch]$UploadOnly,
    [string[]]$Runtimes = @('win-x64', 'win-arm64'),
    [string]$WorkDirectory
)


$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'R2Distribution.Common.ps1')
. (Join-Path $PSScriptRoot 'WorkDirectory.Common.ps1')

$Bucket = 'lhamiel-updates'
$BaseUrl = 'https://lhamiel.kagayoi.com'
$ZoneName = 'kagayoi.com'
$AccountId = '10901bfadbf1005164774a7350082985'
$SecretsPath = 'D:\Dev\Secret\secrets.json'
$CertSubjectName = 'Open Source Developer Yuichiro Shinozaki'

$RuntimeMatrix = @{
    'win-x64'   = @{ PlatformTarget = 'x64';   Channel = 'win' }
    'win-arm64' = @{ PlatformTarget = 'ARM64'; Channel = 'win-arm64' }
}

$RepoRoot = Split-Path -Parent $PSScriptRoot
Set-Location $RepoRoot
$versionNode = ([xml](Get-Content (Join-Path $RepoRoot 'Directory.Build.props') -Raw)).SelectSingleNode('/Project/PropertyGroup/Version')
$version = if ($versionNode) { $versionNode.InnerText.Trim() } else { $null }
if (-not $version -or $version -notmatch '^\d+\.\d+\.\d+(\.\d+)?$') { throw 'Directory.Build.props の <Version> が不正です' }
if (-not $WorkDirectory) {
    if ($ReusePublish -or $UploadOnly) { throw '再開時は既存の絶対 Temp パスを -WorkDirectory に指定してください。' }
    $WorkDirectory = Join-Path ([IO.Path]::GetTempPath()) "Codex\Lhamiel\release-$version-$([guid]::NewGuid().ToString('N'))"
}
$WorkDir = Resolve-ExternalWorkDirectory -Path $WorkDirectory -RepositoryRoot $RepoRoot -RequireUserTemp
if (-not $UploadOnly -and -not $ReusePublish -and (Test-Path -LiteralPath $WorkDir) -and @(Get-ChildItem -LiteralPath $WorkDir -Force).Count) {
    throw "WorkDirectory が空ではありません: $WorkDir。新しい空のフォルダーを指定するか、中身を確かめて削除してください。"
}
$ArtifactsDir = Join-Path $WorkDir 'packages'
Write-Host "作業ディレクトリ: $WorkDir"
$previousTemp = $env:TEMP
$previousTmp = $env:TMP
$toolTemp = Join-Path $WorkDir 'temp'
New-Item -ItemType Directory -Path $toolTemp -Force | Out-Null
$env:TEMP = $toolTemp
$env:TMP = $toolTemp
try {
$VpkVersion = (Invoke-RestMethod 'https://api.nuget.org/v3-flatcontainer/vpk/index.json' -TimeoutSec 30).versions |
    Where-Object { $_ -notmatch '-' } | Select-Object -Last 1
if (-not $VpkVersion) { throw 'vpk の最新安定版バージョンの取得に失敗しました (NuGet API)' }
Write-Host "vpk 最新安定版: $VpkVersion"


function Get-ChannelReleaseFileName {
    param([string]$Channel, [string[]]$AssetFileName)
    $names = @($AssetFileName) + @("releases.$Channel.json", "assets.$Channel.json", "Lhamiel-$Channel-Setup.exe", "Lhamiel-$Channel-Portable.zip")
    $names += if ($Channel -eq 'win') { 'RELEASES' } else { "RELEASES-$Channel" }
    return $names
}

function Invoke-Native {
    param([string]$Description, [scriptblock]$Block)
    & $Block
    if ($LASTEXITCODE -ne 0) { throw "$Description が失敗しました (exit $LASTEXITCODE)" }
}

Write-Host '== プリフライト ==' -ForegroundColor Cyan

if (-not ${env:ProgramFiles(x86)}) { ${env:ProgramFiles(x86)} = 'C:\Program Files (x86)' }

$vsInstallerDir = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer'
if ($env:PATH -notlike "*$vsInstallerDir*") { $env:PATH = "$env:PATH;$vsInstallerDir" }

$env:DOTNET_ROLL_FORWARD = 'Major'

$vswhere = Join-Path $vsInstallerDir 'vswhere.exe'
$visualStudioPath = & $vswhere -latest -prerelease -products * -property installationPath |
    Select-Object -First 1
if (-not $visualStudioPath) { throw 'Visual Studio のインストール先が見つかりません' }
$developerShell = Join-Path $visualStudioPath 'Common7\Tools\Microsoft.VisualStudio.DevShell.dll'
if (-not (Test-Path -LiteralPath $developerShell)) { throw "Developer Shell が見つかりません: $developerShell" }
Import-Module $developerShell -ErrorAction Stop

Write-Host "バージョン: $version"

. (Join-Path $PSScriptRoot 'Sigilune.Common.ps1')
if (-not $UploadOnly) {
    $Sigilune = Resolve-SigiluneExe
    Connect-Sigilune -SigiluneExe $Sigilune
    $SignTemplate = "`"$Sigilune`" sign {{file}}"
}

$vpkInstalled = (dotnet tool list --global | Select-String -SimpleMatch 'vpk') -match [regex]::Escape($VpkVersion)
if (-not $vpkInstalled) {
    Write-Host "vpk $VpkVersion をインストールします..."
    dotnet tool uninstall --global vpk 2>$null | Out-Null
    Invoke-Native 'vpk のインストール' { dotnet tool install --global vpk --version $VpkVersion }
}

if (-not $SkipUpload) {
    if (-not $env:CLOUDFLARE_API_TOKEN) {
        $secrets = Get-Content $SecretsPath -Raw | ConvertFrom-Json
        if (-not $secrets.cloudflare.api_token) { throw "secrets.json に cloudflare.api_token が見つかりません" }
        $env:CLOUDFLARE_API_TOKEN = $secrets.cloudflare.api_token
    }
    $env:CLOUDFLARE_ACCOUNT_ID = $AccountId

    $cfHeaders = @{ Authorization = "Bearer $($env:CLOUDFLARE_API_TOKEN)" }
    $zoneResp = Invoke-RestMethod -Uri "https://api.cloudflare.com/client/v4/zones?name=$ZoneName" -Headers $cfHeaders -TimeoutSec 30
    if (-not $zoneResp.success -or @($zoneResp.result).Count -eq 0) { throw "Cloudflare zone '$ZoneName' の取得に失敗しました (トークンの zone:read 権限を確認してください)" }
    $zoneId = $zoneResp.result[0].id
    Write-Host "Cloudflare zone: $ZoneName ($zoneId)"
}

New-Item -ItemType Directory -Path $ArtifactsDir -Force | Out-Null

if (-not $UploadOnly) {
foreach ($runtime in $Runtimes) {
    $config = $RuntimeMatrix[$runtime]
    if (-not $config) { throw "未知の runtime: $runtime" }
    $publishDir = Join-Path $WorkDir "publish-$runtime"
    $buildArtifactsDir = Join-Path $WorkDir "build-$runtime"

    if ($ReusePublish -and (Test-Path -LiteralPath (Join-Path $publishDir 'Lhamiel.exe'))) {
        $existingVersion = (Get-Item -LiteralPath (Join-Path $publishDir 'Lhamiel.exe')).VersionInfo.ProductVersion.Split('+')[0]
        if ($existingVersion -ne $version) { throw "既存 publish の version が異なります: $existingVersion" }
        foreach ($name in @('Lhamiel.ShellExtension.dll', 'Lhamiel.ContextMenu.msix')) {
            $sig = Get-AuthenticodeSignature -LiteralPath (Join-Path $publishDir $name)
            if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notlike "CN=$CertSubjectName*" -or -not $sig.TimeStamperCertificate) { throw "再利用できない署名です: $name" }
        }
        Write-Host "== 署名済み publish を再利用: $runtime =="
    } else {
        Write-Host "== publish: $runtime ==" -ForegroundColor Cyan
        Enter-VsDevShell -VsInstallPath $visualStudioPath -SkipAutomaticLocation `
            -DevCmdArguments "-arch=$($config.PlatformTarget.ToLowerInvariant()) -host_arch=x64"
        Invoke-Native "dotnet publish ($runtime)" {
            dotnet publish src/Lhamiel/Lhamiel.csproj -c Release -r $runtime `
                -p:PlatformTarget=$($config.PlatformTarget) -p:OS=Windows_NT -p:IlcUseEnvironmentalTools=true `
                --artifacts-path $buildArtifactsDir -o $publishDir
        }

        Invoke-Native "Windows 11 Shell 統合の生成 ($runtime)" {
            pwsh scripts/build-shell-integration.ps1 `
                -Runtime $runtime `
                -PublishDir $publishDir `
                -WorkDirectory (Join-Path $WorkDir "shell-$runtime") `
                -CertificateSubjectName $CertSubjectName
        }

        $content = Get-Content 'README.md' -Raw -Encoding utf8
        $content = $content -replace '!\[.*?\]\(.*?\)\r?\n?', ''
        $content = $content -replace '<img[^>]*/?>\r?\n?', ''
        $content = $content -replace '\[([^\]]+)\]\(([^\)]+)\)', '$1 ($2)'
        $content = $content -replace '(?m)^#{1,6}\s+', ''
        $content = $content -replace '\*\*([^*]+)\*\*', '$1'
        $content = $content -replace '`([^`]+)`', '$1'
        $content = $content -replace '(?m)^\|(?:[ \t]*:?-+:?[ \t]*\|)+[ \t]*\r?\n?', ''
        $content = $content -replace '(?m)^\|[ \t]*(.*?)[ \t]*\|[ \t]*\r?$', '$1'
        $content = $content -replace '(?m)^>\s*', ''
        $content = $content -replace '\r?\n{3,}', "`n`n"
        [System.IO.File]::WriteAllText((Join-Path $publishDir 'README.txt'), $content.Trim(), [System.Text.Encoding]::UTF8)

    }
    foreach ($required in @(
        'Lhamiel.exe',
        '7z.dll',
        'unlhare.dll',
        'licenses\Kagayoi.UnLhaRe\LICENSE',
        'licenses\Kagayoi.UnLhaRe\THIRD_PARTY_NOTICES.md',
        'licenses\7-Zip\License.txt'
    )) {
        if (-not (Test-Path (Join-Path $publishDir $required))) {
            throw "$required が publish 出力にありません ($runtime)"
        }
    }

    Write-Host "== vpk pack + 署名: $runtime ==" -ForegroundColor Cyan
    Invoke-Native "vpk pack ($runtime)" {
        vpk pack --yes `
            --packId Lhamiel `
            --packVersion $version `
            --packTitle 'Lhamiel' `
            --packAuthors 'Kagayoi' `
            --mainExe Lhamiel.exe `
            --icon (Join-Path 'src' 'Lhamiel' 'icon' 'app.ico') `
            --packDir $publishDir `
            --outputDir $ArtifactsDir `
            --channel $config.Channel `
            --runtime $runtime `
            --shortcuts 'StartMenuRoot,Desktop' `
            --signTemplate $SignTemplate
    }
}

}

foreach ($runtime in $Runtimes) {
    if (-not $RuntimeMatrix[$runtime]) { throw "未知の runtime: $runtime" }
    $channel = $RuntimeMatrix[$runtime].Channel
    $manifest = Get-Content -LiteralPath (Join-Path $ArtifactsDir "releases.$channel.json") -Raw | ConvertFrom-Json
    if (@($manifest.Assets).Count -eq 0) { throw "配信manifestが空です: $channel" }
    foreach ($asset in $manifest.Assets) {
        if ($asset.Version -ne $version -or [IO.Path]::GetFileName($asset.FileName) -ne $asset.FileName) { throw "再開できないmanifestです: $channel" }
        $package = Get-Item -LiteralPath (Join-Path $ArtifactsDir $asset.FileName)
        if ($package.Length -ne $asset.Size -or (Get-FileHash -LiteralPath $package.FullName -Algorithm SHA256).Hash -ne $asset.SHA256) { throw "保存packageが一致しません: $channel" }
    }
    if (-not (Test-Path -LiteralPath (Join-Path $ArtifactsDir "Lhamiel-$channel-Setup.exe"))) { throw "Setupがありません: $channel" }
}

$allFiles = @(Get-ChildItem $ArtifactsDir -File)
$selectedChannels = @($Runtimes | ForEach-Object { $RuntimeMatrix[$_].Channel } | Select-Object -Unique)
$allChannelsSelected = @($RuntimeMatrix.Values | Where-Object { $selectedChannels -notcontains $_.Channel }).Count -eq 0
if ($allChannelsSelected) {
    $releaseFiles = $allFiles
} else {
    $allowed = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($runtime in $Runtimes) {
        $channel = $RuntimeMatrix[$runtime].Channel
        $manifestPath = Join-Path $ArtifactsDir "releases.$channel.json"
        $assetNames = @((Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json).Assets | ForEach-Object { $_.FileName })
        foreach ($n in Get-ChannelReleaseFileName -Channel $channel -AssetFileName $assetNames) { [void]$allowed.Add($n) }
    }
    $releaseFiles = @($allFiles | Where-Object { $allowed.Contains($_.Name) })
    foreach ($skipped in @($allFiles | Where-Object { -not $allowed.Contains($_.Name) })) {
        Write-Host "  対象外 (未検証 channel): $($skipped.Name)" -ForegroundColor Yellow
    }
}

Write-Host '== 署名検証 ==' -ForegroundColor Cyan
foreach ($exe in @($releaseFiles | Where-Object { $_.Extension -eq '.exe' })) {
    $sig = Get-AuthenticodeSignature -LiteralPath $exe.FullName
    if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notlike "CN=$CertSubjectName*" -or -not $sig.TimeStamperCertificate) {
        throw "署名検証失敗: $($exe.Name) → $($sig.Status)"
    }
    Write-Host "  ✅ $($exe.Name): Valid ($($sig.SignerCertificate.Subject -replace ',.*$'))"
}

if ($SkipUpload) {
    Write-Host "`n✅ -SkipUpload 指定のためここで終了。成果物: $ArtifactsDir" -ForegroundColor Green
    $releaseFiles | Format-Table Name, @{n='Size(MB)'; e={[math]::Round($_.Length/1MB,1)}}
    return
}

Write-Host '== R2 アップロード ==' -ForegroundColor Cyan
$uploaded = 0
$uploadFiles = $releaseFiles
$ordered = @($uploadFiles | Where-Object { $_.Name -notmatch '^(?:releases\..*\.json|assets\..*\.json|RELEASES(?:-.*)?)$' }) +
    @($uploadFiles | Where-Object { $_.Name -match '^(?:releases\..*\.json|assets\..*\.json|RELEASES(?:-.*)?)$' })
foreach ($f in $ordered) {
    Write-Host "  ↑ $($f.Name)"
    $immutable = $f.Name -match '(?:\.nupkg$|[-_.]\d+\.\d+\.\d+(?:[-_.]|$))'
    $cacheControl = if ($immutable) { 'public, max-age=31536000, immutable' } else { 'no-cache, must-revalidate' }
    $contentType = switch -Regex ($f.Name) { '\.json$' { 'application/json'; break }; '^RELEASES' { 'text/plain'; break }; '\.(zip|nupkg)$' { 'application/zip'; break }; default { 'application/octet-stream' } }
    Publish-R2Object -AccountId $AccountId -Bucket $Bucket -FilePath $f.FullName -Immutable:$immutable -CacheControl $cacheControl -ContentType $contentType | Out-Null
    $uploaded++
}
Write-Host "✅ R2 アップロード完了: $uploaded ファイル"

Write-Host '== Cloudflare キャッシュパージ ==' -ForegroundColor Cyan
$purgeUrls = @($releaseFiles | Where-Object { $_.Name -notlike '*.nupkg' } | ForEach-Object { "$BaseUrl/$($_.Name)" })
if ($purgeUrls.Count -gt 0) {
    try {
        for ($i = 0; $i -lt $purgeUrls.Count; $i += 30) {
            $batch = $purgeUrls[$i..[Math]::Min($i + 29, $purgeUrls.Count - 1)]
            $purgeBody = [PSCustomObject]@{ files = $batch } | ConvertTo-Json -Compress
            $purgeResp = Invoke-RestMethod -Method Post -Uri "https://api.cloudflare.com/client/v4/zones/$zoneId/purge_cache" `
                -Headers $cfHeaders -ContentType 'application/json' -Body $purgeBody -TimeoutSec 30
            if (-not $purgeResp.success) { throw "Cloudflare キャッシュパージに失敗しました: $($purgeResp.errors | ConvertTo-Json -Compress)" }
        }
        Write-Host "  ✅ パージ: $($purgeUrls.Count) URL"
        $purgeUrls | ForEach-Object { Write-Host "     $_" }
    } catch {
        throw "アップロード済みですが、キャッシュパージの受付を確認できません: $($_.Exception.Message)"
    }
} else {
    Write-Host '  パージ対象なし'
}

Write-Host '== 旧 nupkg クリーンアップ ==' -ForegroundColor Cyan
$keep = @{}
$manifests = @($releaseFiles | Where-Object { $_.Name -like 'releases.*.json' })
if (-not $manifests) { throw 'packages に releases.*.json が見つかりません' }
foreach ($m in $manifests) {
    foreach ($asset in (Get-Content $m.FullName -Raw | ConvertFrom-Json).Assets) {
        if ($asset.FileName) { $keep[$asset.FileName] = $true }
    }
}

$api = "https://api.cloudflare.com/client/v4/accounts/$AccountId/r2/buckets/$Bucket"
$headers = @{ Authorization = "Bearer $($env:CLOUDFLARE_API_TOKEN)" }

$allKeys = [System.Collections.Generic.List[string]]::new()
$cleanupAborted = $false
$remoteManifestKeys = @()
$manifestClient = $null
try {
    $cursor = ''
    while ($true) {
        $uri = "$api/objects?per_page=1000" + $(if ($cursor) { "&cursor=$([uri]::EscapeDataString($cursor))" })
        $resp = Invoke-RestMethod -Uri $uri -Headers $headers -TimeoutSec 30
        foreach ($obj in $resp.result) { $allKeys.Add($obj.key) }
        $info = $resp.PSObject.Properties['result_info']
        if (-not $info -or -not $info.Value) { break }
        $truncated = $info.Value.PSObject.Properties['is_truncated']
        if (-not $truncated -or -not $truncated.Value) { break }
        $cursorProp = $info.Value.PSObject.Properties['cursor']
        $cursor = if ($cursorProp) { $cursorProp.Value } else { '' }
        if (-not $cursor) { break }
    }

    $remoteManifestKeys = @($allKeys | Where-Object { $_ -match '^releases\.[^/]+\.json$' })
    $manifestClient = New-R2DistributionClient
    foreach ($localManifest in $manifests) {
        if ($remoteManifestKeys -notcontains $localManifest.Name) {
            throw "アップロード済みの $($localManifest.Name) がバケット一覧にありません"
        }
    }
    $manifestCredentials = Get-R2DistributionCredentials -Client $manifestClient -AccountId $AccountId -ApiToken $env:CLOUDFLARE_API_TOKEN
    foreach ($manifestKey in $remoteManifestKeys) {
        $manifestBuffer = [IO.MemoryStream]::new()
        try {
            [Kagayoi.R2.Transfer]::GetArtifactObject($manifestClient, $manifestCredentials, $AccountId, $Bucket, $manifestKey,
                $manifestBuffer, 16MB, -1, $null)
            $manifestBuffer.Position = 0
            $reader = [IO.StreamReader]::new($manifestBuffer, [Text.UTF8Encoding]::new($false), $true)
            try { $manifestJson = $reader.ReadToEnd() } finally { $reader.Dispose() }
        } finally {
            $manifestBuffer.Dispose()
        }
        $remoteManifest = $manifestJson | ConvertFrom-Json
        if ($null -eq $remoteManifest.Assets) { throw "Assets がありません: $manifestKey" }
        foreach ($asset in @($remoteManifest.Assets)) {
            if ([string]::IsNullOrWhiteSpace([string]$asset.FileName)) { throw "FileName が空の asset があります: $manifestKey" }
            $keep[[string]$asset.FileName] = $true
        }
    }
} catch {
    $cleanupAborted = $true
    Write-Warning "  R2 上のオブジェクト一覧または manifest を取得・解析できないため、旧版クリーンアップを中止します (リリース自体は完了しています) — $($_.Exception.Message)"
} finally {
    if ($manifestClient) { $manifestClient.Dispose() }
}

if (-not $cleanupAborted) {
Write-Host "  保持対象 (manifest 参照): $($keep.Count) 件 (R2 上の manifest: $($remoteManifestKeys.Count) 件)"

$KeepVersionCount = 2
$versionPattern = '(\d+\.\d+\.\d+)'
$allVersions = @(
    $allKeys | ForEach-Object {
        $m = [regex]::Match($_, $versionPattern)
        if ($m.Success) { $m.Groups[1].Value }
    } | Sort-Object -Property { [version]$_ } -Unique
)
$keepVersions = @($allVersions | Select-Object -Last $KeepVersionCount)
Write-Host "  保持バージョン: $($keepVersions -join ', ') (全 $($allVersions.Count) 世代)"

$toDelete = $allKeys | Where-Object {
    if ($keep.ContainsKey($_)) { return $false }
    $m = [regex]::Match($_, $versionPattern)
    if (-not $m.Success) { return $false }
    return $keepVersions -notcontains $m.Groups[1].Value
}
if (-not $toDelete) {
    Write-Host '  ✅ 削除対象なし'
} else {
    $deleted = 0; $failed = 0
    foreach ($key in $toDelete) {
        $encoded = [uri]::EscapeDataString($key)
        try {
            Invoke-RestMethod -Method Delete -Uri "$api/objects/$encoded" -Headers $headers -TimeoutSec 30 | Out-Null
            Write-Host "  🗑️  $key"
            $deleted++
        } catch {
            Write-Warning "  削除失敗: $key — $($_.Exception.Message)"
            $failed++
        }
    }
    Write-Host "  🧹 クリーンアップ: $deleted 削除 / $failed 失敗"
    if ($failed -gt 0 -and $deleted -eq 0) { throw '旧 nupkg の削除がすべて失敗しました。API token の権限を確認してください。' }
}
}

Write-Host '== packages.lock.json クリーンアップ ==' -ForegroundColor Cyan
try {
    Invoke-Native 'dotnet restore --force-evaluate' {
        dotnet restore Lhamiel.slnx --force-evaluate --artifacts-path (Join-Path $WorkDir 'restore')
    }
    Invoke-Native 'dotnet restore --locked-mode (clean lock 検証)' {
        dotnet restore Lhamiel.slnx --locked-mode --artifacts-path (Join-Path $WorkDir 'restore')
    }
    Write-Host '  ✅ packages.lock.json は RID なし clean 状態 (locked-mode 検証 OK)'
} catch {
    Write-Warning "  packages.lock.json のクリーンアップに失敗しました (アップロード済みリリースには影響なし)。外部作業ディレクトリを --artifacts-path に指定して手動 restore してください — $($_.Exception.Message)"
}

Write-Host "`n🎉 リリース完了: v$version → $BaseUrl" -ForegroundColor Green

} finally {
    $env:TEMP = $previousTemp
    $env:TMP = $previousTmp
}
