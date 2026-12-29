# 配布用の単一実行ファイル（.NET 10 ランタイム同梱・自己完結版）を出力するスクリプト
# 通常権限 UI（DbDServerGuard.exe）と LocalSystem サービス（DbDServerGuard.Service.exe）の両方を出力する
param(
    [switch]$FrameworkDependent
)

$ErrorActionPreference = "Stop"
$projectRoot = Split-Path -Parent $PSScriptRoot
$appProj = Join-Path $projectRoot "src\DbDServerGuard.App\DbDServerGuard.App.csproj"
$svcProj = Join-Path $projectRoot "src\DbDServerGuard.Service\DbDServerGuard.Service.csproj"
$outDir = Join-Path $projectRoot "dist\win-x64"

if (Test-Path $outDir) {
    Remove-Item -Recurse -Force $outDir
}

# ビルドした人のフォルダ名（ユーザー名を含む）を、配布する EXE に残さない
$pathMap = "-p:PathMap=$projectRoot=/_"

Push-Location $projectRoot
try {
    if ($FrameworkDependent) {
        Write-Host "軽量版（.NET 10 ランタイム必須）をビルドします..." -ForegroundColor Cyan
        dotnet publish $appProj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true $pathMap -o $outDir
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        dotnet publish $svcProj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true $pathMap -o $outDir
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
    else {
        Write-Host "配布用・自己完結版（.NET 10 同梱）をビルドします..." -ForegroundColor Cyan
        # IncludeNativeLibrariesForSelfExtract は使わない。
        # ユーザーが書き換えられる %TEMP% に DLL を展開してしまうため。
        dotnet publish $appProj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true $pathMap -o $outDir
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        dotnet publish $svcProj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true $pathMap -o $outDir
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
}
finally {
    Pop-Location
}

Write-Host ""
Write-Host "出力完了: $outDir" -ForegroundColor Green
Write-Host "配布時は、DbDServerGuard.exe / DbDServerGuard.Service.exe / DLL / regions.json をフォルダごと渡してください。"
Write-Host "起動後、画面上部の「バックグラウンド機能をセットアップ」ボタンから 1 クリックで導入できます。"
Write-Host ""
Write-Host "=== 配布対象全ファイル SHA-256（別経路での真正性確認用・.pdb 除く）===" -ForegroundColor Yellow
Get-ChildItem -Path $outDir -File |
    Where-Object { $_.Extension -ne ".pdb" } |
    Sort-Object Name |
    ForEach-Object {
        $hash = (Get-FileHash -Algorithm SHA256 -Path $_.FullName).Hash
        Write-Host ("{0,-30} {1}" -f $_.Name, $hash)
    }
