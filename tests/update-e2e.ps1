# 更新の通し試験。サービスの登録と Program Files の書き換えを行うため、使い捨ての GitHub Actions の Windows でだけ動かす
param([Parameter(Mandatory = $true)][string]$OutputDirectory)

$ErrorActionPreference = "Stop"
if ($env:GITHUB_ACTIONS -ne "true") {
    throw "この試験は実際にサービスを入れ替えるため、GitHub Actions 以外では動かしません。"
}

$root = Split-Path -Parent $PSScriptRoot
$work = Join-Path $env:RUNNER_TEMP "update-e2e"
$installed = Join-Path $env:ProgramFiles "DbDServerGuard"
$installedUi = Join-Path $installed "DbDServerGuard.exe"
$installedService = Join-Path $installed "DbDServerGuard.Service.exe"
$downloads = Join-Path $env:LOCALAPPDATA "DbDServerGuard\updates"
New-Item -ItemType Directory $work, $OutputDirectory -Force | Out-Null
$OutputDirectory = (Resolve-Path $OutputDirectory).Path
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms, System.Drawing

function Assert($condition, $message) {
    if (-not $condition) { throw "失敗: $message" }
    Write-Host "[PASS] $message"
}

function Edit($path, $old, $new) {
    $full = Join-Path $root $path
    $text = [IO.File]::ReadAllText($full)
    if (-not $text.Contains($old)) { throw "$path に $old がない" }
    [IO.File]::WriteAllText($full, $text.Replace($old, $new))
}

function Invoke-Checked([scriptblock]$command) {
    & $command
    if ($LASTEXITCODE -ne 0) { throw "終了コード $LASTEXITCODE : $command" }
}

function Get-FileVersion($path) { (Get-Item $path).VersionInfo.FileVersion }

function Wait-Until([scriptblock]$condition, $seconds, $message) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline) {
        $value = & $condition
        if ($value) { return $value }
        Start-Sleep -Milliseconds 500
    }
    Save-Screenshot "timeout"
    throw "時間切れ: $message"
}

function Find-Element($processId, $automationId) {
    $condition = [Windows.Automation.AndCondition]::new(
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty, $processId),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, $automationId))
    [Windows.Automation.AutomationElement]::RootElement.FindFirst([Windows.Automation.TreeScope]::Descendants, $condition)
}

function Save-Screenshot($name) {
    $bounds = [Windows.Forms.Screen]::PrimaryScreen.Bounds
    $bitmap = [Drawing.Bitmap]::new($bounds.Width, $bounds.Height)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    $graphics.CopyFromScreen($bounds.Location, [Drawing.Point]::Empty, $bounds.Size)
    $path = Join-Path $OutputDirectory "$name.jpg"
    $bitmap.Save($path, [Drawing.Imaging.ImageFormat]::Jpeg)
    # 成果物をダウンロードできない環境でも見られるよう、ログにも残す
    Write-Host "::group::$name.jpg (Base64)"
    Write-Host "JPEG:$([Convert]::ToBase64String([IO.File]::ReadAllBytes($path)))"
    Write-Host "::endgroup::"
    $graphics.Dispose(); $bitmap.Dispose()
}

# 1. 試験用の鍵と接続先で、旧版（今の版）と、版番号だけ上げた新版を作る
$env:DSG_TEST_SIGNING_PASSWORD = "e2e-only-password"
$keyPath = Join-Path $work "test-key.pem"
Edit "src\DbDServerGuard.Core\Updates\UpdateClient.cs" "https://github.com/kappa32o/DbDServerGuard/releases" "http://localhost:8765/releases"
Invoke-Checked { dotnet run --project "$root\tools\UpdateSigner" -c Release -- new-key $keyPath "$root\src\DbDServerGuard.Core\Updates\update-public-keys.txt" }
Invoke-Checked { & "$root\scripts\publish.ps1" }
Copy-Item "$root\dist\win-x64" "$work\old" -Recurse

$oldServiceVersion = Get-FileVersion "$work\old\DbDServerGuard.Service.exe"
$oldVersion = ($oldServiceVersion -split "\.")[0..2] -join "."
$revision = ($oldServiceVersion -split "\.")[3]
$newVersion = "99.0.0"
Edit "src\DbDServerGuard.Core\IpcMessages.cs" "$oldVersion-svc$revision" "$newVersion-svc$revision"
Edit "src\DbDServerGuard.Service\DbDServerGuard.Service.csproj" "<Version>$oldVersion</Version>" "<Version>$newVersion</Version>"
Edit "src\DbDServerGuard.Service\DbDServerGuard.Service.csproj" "<FileVersion>$oldServiceVersion</FileVersion>" "<FileVersion>$newVersion.$revision</FileVersion>"
Edit "src\DbDServerGuard.App\DbDServerGuard.App.csproj" "<Version>$oldVersion</Version>" "<Version>$newVersion</Version>"
Invoke-Checked { & "$root\scripts\release.ps1" -KeyPath $keyPath }

$www = Join-Path $work "www"
New-Item -ItemType Directory "$www\releases\latest\download", "$www\releases\download\v$newVersion" -Force | Out-Null
Copy-Item "$root\dist\release\update.json" "$www\releases\latest\download"
Copy-Item "$root\dist\release\DbDServerGuard-win-x64.zip" "$www\releases\download\v$newVersion"
$server = Start-Process python -ArgumentList "-m", "http.server", "8765", "--bind", "127.0.0.1", "--directory", $www -PassThru -WindowStyle Hidden

try {
    # 2. 旧版を導入する
    Invoke-Checked { & "$work\old\DbDServerGuard.Service.exe" --install --source "$work\old" }
    Assert ((Get-Service DbDServerGuardService).Status -eq "Running") "旧版のサービスが動いている"

    # 3. 改ざんした zip は、何も変えずに拒否する
    Copy-Item "$root\dist\release" "$work\tampered" -Recurse
    $zip = [IO.File]::Open("$work\tampered\DbDServerGuard-win-x64.zip", "Open", "ReadWrite")
    $zip.Position = $zip.Length / 2; $byte = $zip.ReadByte(); $zip.Position--; $zip.WriteByte($byte -bxor 1); $zip.Dispose()
    & $installedService --install-update "$work\tampered"
    Assert ($LASTEXITCODE -eq 17) "改ざんした zip を終了コード 17 で拒否する"
    Assert ((Get-FileVersion $installedService) -eq $oldServiceVersion) "拒否したあとも旧版のまま"
    Assert ((Get-Service DbDServerGuardService).Status -eq "Running") "拒否したあともサービスが動いている"

    # 4. 画面のボタンから更新する。画面は Program Files から起動したまま入れ替える
    $settings = Join-Path $env:LOCALAPPDATA "DbDServerGuard\settings.json"
    New-Item -ItemType Directory (Split-Path $settings) -Force | Out-Null
    '{ "Language": "ja", "StartupPromptShown": true, "RegionPromptShown": true, "PingThresholdVersion": 1 }' | Set-Content $settings
    $oldUi = Start-Process $installedUi -PassThru
    $button = Wait-Until { Find-Element $oldUi.Id "InstallUpdateButton" } 60 "更新の案内が出る"
    Start-Sleep -Seconds 3
    Save-Screenshot "1-更新の案内"
    $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()

    $newUi = Wait-Until { Get-Process DbDServerGuard -ErrorAction SilentlyContinue | Where-Object { $_.Id -ne $oldUi.Id } } 180 "新しい版の画面が起動する"
    Wait-Until { $oldUi.HasExited } 30 "旧版の画面が終了する" | Out-Null
    Wait-Until { Find-Element $newUi.Id "AppVersionText" } 60 "新しい版の画面が表示される" | Out-Null
    Start-Sleep -Seconds 5
    Save-Screenshot "2-更新後"
    $versionText = (Find-Element $newUi.Id "AppVersionText").Current.Name
    Assert ($versionText -eq "DbDServerGuard v$newVersion") "画面の版が新しい: $versionText"
    Assert ($oldUi.ExitCode -eq 0) "旧版の画面が正常に終了した: $($oldUi.ExitCode)"
    Assert ((Get-FileVersion $installedService) -eq "$newVersion.$revision") "サービスの EXE が新しい"
    Assert ((Get-Service DbDServerGuardService).Status -eq "Running") "新しいサービスが動いている"
    Assert (-not (Test-Path $downloads)) "ダウンロードしたファイルが片付いている"
    Assert (-not (Test-Path "$env:ProgramData\DbDServerGuard\update-staging")) "作業フォルダが片付いている"
    Stop-Process -Id $newUi.Id

    # 5. 古い版へは更新しない
    & $installedService --install-update "$root\dist\release"
    Assert ($LASTEXITCODE -eq 16) "同じ版の更新を終了コード 16 で拒否する"

    # 6. 新しいサービスが起動しないときは、前の版へ戻す
    Copy-Item "$root\dist\win-x64" "$work\broken" -Recurse
    $before = (Get-FileHash $installedService).Hash
    $broken = [IO.File]::Open("$work\broken\DbDServerGuard.Service.exe", "Open", "ReadWrite")
    # EXE の入口の印（PE）を壊す。版番号は読めるが起動できない状態にする
    $broken.Position = 0x3C; $offset = $broken.ReadByte() + 256 * $broken.ReadByte()
    $broken.Position = $offset + 4; $broken.WriteByte(0); $broken.WriteByte(0); $broken.Dispose()
    Write-Host "壊した EXE の版: $(Get-FileVersion "$work\broken\DbDServerGuard.Service.exe")"
    & "$root\dist\win-x64\DbDServerGuard.Service.exe" --install --source "$work\broken"
    Assert ($LASTEXITCODE -eq 13) "起動しない版の導入が終了コード 13 で失敗する"
    Assert ((Get-FileHash $installedService).Hash -eq $before) "前の版のファイルへ戻っている"
    Assert ((Get-Service DbDServerGuardService).Status -eq "Running") "前の版のサービスが動いている"
    $names = (Get-ChildItem $installed).Name
    Write-Host "配置先: $($names -join ', ')"
    Assert (-not ($names -match "\.old-")) "退避したファイルが残っていない"
}
finally {
    Stop-Process -Id $server.Id -ErrorAction SilentlyContinue
}
Write-Host "すべて成功"
# 直前に確かめた「失敗するはずの導入」の終了コードを、試験の結果として返さない
exit 0
