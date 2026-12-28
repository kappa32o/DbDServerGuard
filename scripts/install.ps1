# publish.ps1 の出力を Program Files に配置し、LocalSystem Windows サービスを登録・起動するスクリプト（管理者として実行）
$ErrorActionPreference = "Stop"
$projectRoot = Split-Path -Parent $PSScriptRoot
$sourceDir = Join-Path $projectRoot "dist\win-x64"
$svcExe = Join-Path $sourceDir "DbDServerGuard.Service.exe"

$identity = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $identity.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "PowerShell を「管理者として実行」で開いてから、もう一度実行してください。"
}
if (-not (Test-Path $svcExe)) {
    throw "先に scripts\publish.ps1 を実行してください。見つからない場所: $svcExe"
}
if (Get-Process -Name "DbDServerGuard" -ErrorAction SilentlyContinue) {
    throw "DbDServerGuard が起動中です。「アプリを完全終了」で終了してから実行してください。"
}

& $svcExe --install --source $sourceDir
# 20 = 成功（旧 FW ルールの有無だけ確認できず。詳細は上に表示済み）
if ($LASTEXITCODE -ne 0 -and $LASTEXITCODE -ne 20) {
    exit $LASTEXITCODE
}

Write-Host "配置・サービス登録完了: $env:ProgramFiles\DbDServerGuard\DbDServerGuard.exe" -ForegroundColor Green
Write-Host "今後は通常権限のまま DbDServerGuard.exe を起動できます（UAC 不要）。"
