# hosts 制限を解除し、LocalSystem Windows サービスとスタートアップ登録を削除するスクリプト（管理者として実行）
$ErrorActionPreference = "Stop"
$installedSvc = Join-Path $env:ProgramFiles "DbDServerGuard\DbDServerGuard.Service.exe"

$identity = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $identity.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "PowerShell を「管理者として実行」で開いてから、もう一度実行してください。"
}
if (Get-Process -Name "DbDServerGuard" -ErrorAction SilentlyContinue) {
    throw "DbDServerGuard が起動中です。「アプリを完全終了」で終了してから実行してください。"
}

if (Test-Path $installedSvc) {
    & $installedSvc --uninstall
    # 20 = 成功（旧 FW ルールの有無だけ確認できず。詳細は上に表示済み）
    if ($LASTEXITCODE -ne 0 -and $LASTEXITCODE -ne 20) {
        exit $LASTEXITCODE
    }
}
else {
    sc.exe stop DbDServerGuardService 2>$null | Out-Null
    sc.exe delete DbDServerGuardService 2>$null | Out-Null
    schtasks.exe /Delete /TN "DbDServerGuard" /F 2>$null | Out-Null
}

Remove-ItemProperty -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name "DbDServerGuard" -ErrorAction SilentlyContinue
Write-Host "アンインストール完了（保護解除・サービス削除・自動起動解除）。" -ForegroundColor Green
Write-Host "不要であれば $env:ProgramFiles\DbDServerGuard と $env:ProgramData\DbDServerGuard を削除してください。"
