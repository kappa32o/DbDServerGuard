# 配布用の zip を作り、更新情報（update.json）に署名するスクリプト。アップロードはしない
param(
    [Parameter(Mandatory = $true)]
    [string]$KeyPath
)

$ErrorActionPreference = "Stop"
$projectRoot = Split-Path -Parent $PSScriptRoot
$publishDir = Join-Path $projectRoot "dist\win-x64"
$releaseDir = Join-Path $projectRoot "dist\release"
$zipPath = Join-Path $releaseDir "DbDServerGuard-win-x64.zip"
$manifestPath = Join-Path $releaseDir "update.json"

if (-not (Test-Path $KeyPath)) {
    throw "秘密鍵が見つかりません: $KeyPath"
}

& (Join-Path $PSScriptRoot "publish.ps1")
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

# ユーザー名を含むフォルダ名が EXE に残っていれば、公開前に止める
$latin1 = [Text.Encoding]::GetEncoding(28591)
foreach ($exe in Get-ChildItem $publishDir -Filter "DbDServerGuard*.exe") {
    $content = $latin1.GetString([IO.File]::ReadAllBytes($exe.FullName))
    foreach ($private in @($projectRoot, $env:USERPROFILE)) {
        foreach ($encoding in @([Text.Encoding]::UTF8, [Text.Encoding]::Unicode)) {
            if ($content.IndexOf($latin1.GetString($encoding.GetBytes($private)), [StringComparison]::OrdinalIgnoreCase) -ge 0) {
                throw "$($exe.Name) に、この PC のフォルダ名が含まれています: $private"
            }
        }
    }
}

if (Test-Path $releaseDir) {
    Remove-Item -Recurse -Force $releaseDir
}
New-Item -ItemType Directory $releaseDir | Out-Null
$files = Get-ChildItem $publishDir -File | Where-Object { $_.Extension -ne ".pdb" }
Compress-Archive -Path $files.FullName -DestinationPath $zipPath

Push-Location $projectRoot
try {
    dotnet run --project tools\UpdateSigner -c Release -- sign $KeyPath $zipPath $manifestPath
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
finally {
    Pop-Location
}

Write-Host ""
Write-Host "リリースに載せるファイル: $releaseDir" -ForegroundColor Green
Get-ChildItem $releaseDir -File | ForEach-Object { Write-Host ("{0,-30} {1}" -f $_.Name, (Get-FileHash -Algorithm SHA256 $_.FullName).Hash) }
