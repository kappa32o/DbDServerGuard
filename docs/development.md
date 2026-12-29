# 開発者向けの情報

使い方は [README](../README.md) を見てください。

## 必要なもの

- Windows 10 / 11（x64）
- .NET 10 SDK（バージョンは `global.json` で指定。外部 NuGet パッケージへの依存なし）
  - 標準以外の場所に置いた SDK を使うときは、先に PATH へ足す。例: `$env:PATH = "$HOME\dotnet-sdk-10;$env:PATH"`

## ビルド・起動方法

```powershell
# ビルド（プロジェクト直下で実行）
dotnet build DbDServerGuard.sln -c Release

# 単体テストの実行
dotnet run --project tests\DbDServerGuard.Tests\DbDServerGuard.Tests.csproj

# 起動（通常権限で起動し、初回のみ画面上からバックグラウンド機能をセットアップできます）
.\src\DbDServerGuard.App\bin\Release\net10.0-windows\DbDServerGuard.exe
```

## 配布用ビルド

```powershell
# .NET 10 未導入のPCでも動く自己完結版を dist\win-x64 に出力（配布時はフォルダごと渡す）
.\scripts\publish.ps1

# Program Files に配置＆LocalSystem サービスを登録（管理者 PowerShell、またはアプリ画面から 1 クリック）
.\scripts\install.ps1

# 保護解除とサービス削除
.\scripts\uninstall.ps1
```

### 配布ファイルの改ざん確認（SHA-256 照合）

`scripts\publish.ps1` を実行すると、配布対象となる全ファイル（`.exe`・`regions.json`・5 つの `*_cor3.dll`）の SHA-256 が表示されます。受け取った側は導入前に配布フォルダで次を実行し、配布元から別経路（Discord 等）で共有された一覧と一致することを確認できます。

```powershell
Get-ChildItem -File | Where-Object { $_.Extension -ne ".pdb" } | Sort-Object Name | ForEach-Object { "{0,-30} {1}" -f $_.Name, (Get-FileHash -Algorithm SHA256 $_.FullName).Hash }
```

## 設計資料

- [詳細設計書: 画面・処理の流れ・クラス・保存データ](design.md)
- [ADR-001: 基本設計とトレードオフ](ADR-001-architecture.md)
- [ADR-002: 自動起動と Program Files への配置](ADR-002-autostart.md)
- [ADR-003: 管理者権限常駐アプリとしてのセキュリティ強化](ADR-003-security-hardening.md)
- [ADR-004: 権限分離（通常権限 UI ＋ LocalSystem サービス）](ADR-004-privilege-separation.md)
- [ADR-005: FW 厳格モードの廃止と hosts＋ロビー監視への一本化](ADR-005-hosts-and-overlay-focus.md)
- [ADR-006: 多言語対応と優先地域の切り替え](ADR-006-localization.md)
- [ADR-007: アプリからの更新（鍵の作成とリリースの手順）](ADR-007-auto-update.md)
- [脆弱性診断レポート（2026-12-28）](security-review-2026-12-28.md)
