# DbDServerGuard

日本語 | [English](README.en.md) | [한국어](README.ko.md)

Dead by Daylight のマッチング先を日本サーバー（東京: `ap-northeast-1`）中心に制御・監視するための Windows 専用ツールです。

`hosts` ファイルによる GameLift Ping 計測先の制御を基本とし、リアルタイムの接続サーバー監視・ロビー Ping オーバーレイ・海外ロビー警告通知・DbD 終了時の自動解除・セルフチェック診断を備えています。

## 主な機能

- **日本向けワンクリック切替（ソロ／パーティー共通で安全）**：「東京のみ」「東京＋ソウル（過疎時）」「すべて解除」をワンクリックで切り替え。試合サーバーへの UDP 通信自体を遮断しないため、パーティー参加時の事故やロード落ちペナルティを起こしません。
- **安全な `hosts` 編集**：マーカー管理、NTFS 権限・読み取り専用属性の保持、管理外競合行の一時退避と復元、変更直後の DNS キャッシュフラッシュ。
- **リアルタイム接続サーバー検知＆ロビー Ping オーバーレイ**：Windows カーネル ETW（フォールバック時は Raw Socket）で UDP 7777–7820 の通信を監視し、接続リージョン（AWS 公式リスト・逆引き DNS・HTTPS GeoIP）とハンドシェイク推定 Ping を算出。ロビー滞在中のみ画面隅へクリックスルーの透過オーバーレイを表示し、指定外の海外サーバーや高 Ping（韓国鯖補正）を試合開始前に警告。
- **回線速度の自動キャリブレーション**：起動時に東京・ソウルの GameLift Ping Beacon へ直接計測し、韓国と判定する閾値を自動調整（良い回線は 35 ms 以上、東京への Ping が悪い回線はその分を上乗せ）。画面の Ping は計測値に 5 ms を足した、ゲーム上の表示に近い値。
- **マッチ履歴**：4 分以上の試合を推定 Ping 付きで自動記録し、指定リージョン通り率を集計（ローカル保存のみ）。
- **Dead by Queue 連携**：各リージョンの稼働状況と東京サーバーのキラー／サバイバー待ち時間を表示。
- **権限分離による安全な常駐（UAC なし自動起動）**：画面（`DbDServerGuard.exe`）は通常権限のまま動作し、`hosts` 制御と ETW 監視だけを `LocalSystem` の Windows サービス（`DbDServerGuard.Service.exe`）へ分離。ユーザー環境変数経由のプロファイラ注入を構造的に遮断しつつ、PC 再起動後も UAC ダイアログなしでトレイ常駐可能。
- **DbD 起動時の自動モード確認（既定 ON）**：DbD の起動を検知すると（保護が未有効の場合）自動で最前面に確認画面を表示し、「東京のみ（おすすめ）」「過疎時・安定（東京＋ソウル）」「前回の設定」「有効化しない」を 1 クリックで選択可能。
- **切り忘れ防止（自動解除・既定 ON）**：DbD の起動を検知したあと、終了を確認したら自動で `hosts` を元に戻す。
- **日本語・英語・韓国語対応**：「設定・診断」タブで言語を切り替え。韓国語ではソウルが優先サーバー、東京が過疎時の予備になり、待ち時間や Ping の判定も韓国基準に入れ替わる。英語では国を仮定せず、初回に全リージョンの Ping を測って近いサーバーを選ぶ。優先するサーバーはどの言語でも同じタブから変更できる。
- **外部 `regions.json`＆セルフチェック診断**：リージョン定義を外部 JSON 化し、OS の名前解決が `0.0.0.0` になっているかをボタン 1 つで検証可能。

## 動作要件（技術要件）

### 利用する側（配布版を使う場合）

| 項目 | 要件 |
|---|---|
| **OS** | Windows 10（64bit、バージョン 1607 以降）または Windows 11（64bit）<br>※ 32bit Windows、ARM64 Windows、S モード、macOS、Linux、家庭用ゲーム機は非対応 |
| **CPU アーキテクチャ** | x64（64bit）専用 |
| **ランタイム・追加ドライバ** | **不要**（配布版は .NET 10 ランタイム同梱。Npcap / WinPcap などの外部ドライバも不要） |
| **権限** | 初回セットアップ・更新・アンインストール時のみ管理者権限（UAC 承認）が必要。普段の利用と自動起動は通常権限で動作 |
| **ディスク空き容量** | 約 300 MB 以上（配布版本体 約 236 MB ＋ `Program Files` 配置・キャッシュ・`hosts` バックアップ分） |
| **対応プラットフォーム（PC 版 DbD）** | Steam 版・Epic Games Store 版・Microsoft Store / Xbox PC アプリ版（すべて自動対応・パス指定不要） |
| **ネットワーク環境** | IPv4 でインターネット接続できる環境。OS 標準の `hosts` 解決が有効であること |
| **Windows 標準機能** | 接続誘導は `hosts`、リアルタイム監視は Windows カーネル ETW を使用（ファイアウォール設定は変更しません） |
| **画面設定（任意）** | ロビー Ping オーバーレイをゲーム上に表示する場合は、DbD を「ボーダーレスウィンドウ」または「ウィンドウ」表示にすること（排他フルスクリーンでは前面に表示されません） |

#### ネットワーク・他ソフトとの注意点
- **外部通信先**（補助機能用。オフライン時も `hosts` 制限の本体は動作します）：
  - `https://ip-ranges.amazonaws.com`（AWS 公式 IP リスト取得・地域判定用）
  - `https://freeipapi.com` / `https://ipwho.is` / `https://get.geojs.io`（共有プール IP の地域判定補完）
  - `https://api.deadbyqueue.com`（各リージョンの稼働状況・待ち時間取得）
  - UDP 53（`1.1.1.1` / `8.8.8.8`）・UDP 7770（起動時の回線速度自動キャリブレーション用）
- **セキュリティソフト**：`hosts` ファイルの書き換え保護機能が有効な場合は、例外設定が必要になることがあります。
- **VPN・ゲームブースター（ExitLag 等）**：ゲーム通信を別経路へ転送するツールと併用すると、接続先 IP が中継先になり、地域判定や推定 Ping が実際と異なる場合があります。

### ビルド・開発する側（ソースからビルドする場合のみ）

- Windows 10 / 11（x64）
- .NET 10 SDK（プロジェクト直下の `global.json` でバージョン指定。外部 NuGet パッケージ依存なし）

## ビルド・起動方法

```powershell
# ビルド（プロジェクト直下で実行）
dotnet build DbDServerGuard.sln -c Release

# 単体テストの実行
dotnet run --project tests\DbDServerGuard.Tests\DbDServerGuard.Tests.csproj

# 起動（通常権限で起動し、初回のみ画面上からバックグラウンド機能をセットアップできます）
.\src\DbDServerGuard.App\bin\Release\net10.0-windows\DbDServerGuard.exe
```

## 身内への配布用ビルド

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

## 初回セットアップと自動起動

配布フォルダの `DbDServerGuard.exe` を起動すると通常権限のまま画面が開きます。初回は案内ダイアログ（または上部の「バックグラウンド機能をセットアップ」ボタン）から 1 クリック（初回のみ UAC 承認）で、`C:\Program Files\DbDServerGuard` への配置、`LocalSystem` バックグラウンド機能の登録・起動、通常権限での自動常駐登録（`HKCU\Run`）までまとめて完了できます。

## 設計資料

- [詳細設計書: 画面・処理の流れ・クラス・保存データ](docs/design.md)
- [ADR-001: 基本設計とトレードオフ](docs/ADR-001-architecture.md)
- [ADR-002: 自動起動と Program Files への配置](docs/ADR-002-autostart.md)
- [ADR-003: 管理者権限常駐アプリとしてのセキュリティ強化](docs/ADR-003-security-hardening.md)
- [ADR-004: 権限分離（通常権限 UI ＋ LocalSystem サービス）](docs/ADR-004-privilege-separation.md)
- [ADR-005: FW 厳格モードの廃止と hosts＋ロビー監視への一本化](docs/ADR-005-hosts-and-overlay-focus.md)
- [ADR-006: 多言語対応と優先地域の切り替え](docs/ADR-006-localization.md)
- [脆弱性診断レポート（2026-12-28）](docs/security-review-2026-12-28.md)

## 設定・履歴・hosts バックアップの保存先

- **サービス専用データ（`%ProgramData%\DbDServerGuard` / LocalSystem・管理者のみ書き込み可）**: 書き換え前の `hosts` バックアップ（最大 20 件、同じ内容は 1 件だけ）、AWS IP リストキャッシュ。
- **ユーザー専用データ（`%LOCALAPPDATA%\DbDServerGuard` / 通常権限 UI 専用）**: UI 設定、マッチ履歴、GeoIP キャッシュ。サービスはこのフォルダに一切アクセスしません。
