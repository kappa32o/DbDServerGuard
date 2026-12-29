# DbDServerGuard 詳細設計書

- 対象バージョン: 1.1.0（2026-12-28 権限分離・.NET 10 対応・hosts＋ロビー監視一本化後のコード）
- 判断の理由: [ADR-001 基本設計](ADR-001-architecture.md)、[ADR-002 自動起動](ADR-002-autostart.md)、[ADR-003 セキュリティ強化](ADR-003-security-hardening.md)、[ADR-004 権限分離](ADR-004-privilege-separation.md)、[ADR-005 FW 厳格モード廃止](ADR-005-hosts-and-overlay-focus.md)
- 使い方: [README](../README.md)

この文書は現在のコードの動作を説明する。コードと食い違う場合はコードを正とし、この文書を直す。

## 1. 全体像

Dead by Daylight（以下 DbD）の接続先を、選んだ AWS リージョンに寄せる Windows 用の常駐アプリである。`hosts` ファイルで選択外リージョンの計測用ホスト名を `0.0.0.0` に向けることで、マッチング前の段階で接続候補を整理する（試合サーバーの UDP 通信自体は遮断しないため、パーティー時やロード移行時の切断事故を起こさない）。

制限をすり抜けた場合に備え、Windows カーネル ETW（失敗時は Raw Socket へフォールバック）で UDP 7777–7820 の通信を監視し、接続先リージョンとハンドシェイク往復時間（推定 Ping）を判定してロビー中にオーバーレイ表示・警告する。

### 構成

```text
DbDServerGuard.App（net10.0-windows / WPF / 通常権限 asInvoker）
  │  画面、トレイ、オーバーレイ、HTTPS GeoIP、回線計測、HKCU\Run 自動起動
  │  名前付きパイプ IPC（DbDServerGuard_Service_v1 / 64KB上限 / 固定コマンド）
  ▼
DbDServerGuard.Service（net10.0-windows / LocalSystem Windows サービス）
  │  hosts 制御、AWS リスト（地域判定用）、カーネル ETW / RawSocket 監視
  ▼
DbDServerGuard.Core（net10.0）
     判定、解析、IPC 契約・フレーミング、安全な I/O、パス検証

DbDServerGuard.Tests（net10.0-windows）       Core・Service・App の機能・回帰・セキュリティテスト
data/regions.json                            リージョンとホスト名の定義
scripts/publish.ps1, install.ps1, uninstall.ps1  配布ビルド、サービス導入・削除
```

- 画面（`DbDServerGuard.App`）は通常権限（`asInvoker`）で動き、`unsafe` コードを持たない。
- 特権操作（`hosts` 制御・ETW 監視）は `LocalSystem` の Windows サービス（`DbDServerGuard.Service`）に分離し、ユーザー環境変数経由のコード注入を構造的に遮断する。
- 外部 NuGet パッケージは使わない（Windows サービス制御も `advapi32.dll` の SCM API で直接実装する）。

### 用語

| 用語 | 意味 |
|---|---|
| 適用 | 選んだリージョンに合わせて hosts を書き換えること |
| 解除 | 本アプリが加えた hosts の変更を取り除くこと（旧 v1.0.0 由来の FW ルールが残っていれば併せて削除） |
| 許可リージョン | 接続を制限しないリージョン |
| 管理ブロック | hosts のうち、マーカー `# --+ DbDServerGuard +--` 2 行に挟まれた範囲 |
| 回線キャリブレーション | 東京・ソウルの GameLift Ping Beacon へ直接 UDP 7770 計測し、高 Ping 閾値を自動調整する処理 |

## 2. 画面

### 2.1 画面一覧

| 画面 | 表示される条件 | 役割 |
|---|---|---|
| メイン画面 `MainWindow` | 通常起動、トレイから開いたとき | 状態の確認とすべての操作（簡易 NW ダッシュボード付き） |
| ロビー Ping オーバーレイ `LobbyOverlayWindow` | ロビー滞在中（設定 ON 時）または 5 秒テスト時 | 透過・クリックスルー・フォーカス非奪取で Ping とリージョンを表示 |
| 接続モードの選択 `LaunchPromptWindow` | DbD の起動を検知し、保護が無効のとき | 今回の接続モード（東京のみ／東京＋ソウル等）を選ぶ |
| 初回セットアップ・自動起動確認 `FirstRunStartupWindow` | 初回起動時（サービス未接続または自動起動未登録時） | サービス配置・自動常駐をまとめて案内する |
| しくみ・動作要件 `HowItWorksWindow` | 「しくみ・動作要件」を押したとき | テーマ連動の仕組み図と対応環境・注意点を 2 タブで表示 |
| `regions.json` 内蔵エディタ `RegionsJsonEditorWindow` | 「regions.json を開く」を押したとき | 外部アプリを起動せず、構文・ホスト名検証付きで編集・保存する |
| トレイアイコン | 起動中は常時 | 状態表示とよく使う操作 |

### 2.2 メイン画面

どのタブでも、上部に保護状態、許可リージョン、現在の接続先と推定 Ping、および 3 ノード（`DbD 本体 → hosts 案内 → 接続先サーバー`）の簡易リアルタイム NW ダッシュボードを表示する。指定外・高 Ping・判定不能の接続中は警告バナーも表示する。下部には直近の操作結果と「アプリを完全終了」がある。

| タブ | 主な内容 |
|---|---|
| サーバー | ワンクリック切替、東京の待ち時間、リージョンの個別選択と稼働状況、適用、解除 |
| マッチ履歴 | 現在の接続、指定リージョン通り率、推定 Ping を含む履歴の一覧、不明の再判定、履歴のクリア |
| 設定・診断 | 自動起動、起動時の確認、自動解除、海外・高 Ping 警告、回線自動キャリブレーション、ロビーオーバーレイ位置、テーマ、`regions.json`、サービス管理、hosts の初期化、セルフチェック、動作要件 |

セルフチェックでは、hosts の競合、保護状態、許可・制限リージョンの名前解決（`0.0.0.0` または `NoData` / `HostNotFound` による拒否を確認）、AWS リストキャッシュ、接続監視（使用バックエンド `[ETW]` / `[RawSocket]` を含む）を確認する。

### 2.3 接続モードの選択

| 選択肢 | 許可リージョン |
|---|---|
| 東京のみ（おすすめ） | 東京 |
| 過疎時・安定 | 東京、ソウル |
| 前回の設定を有効化 | 前回と同じ |
| 今回は有効化しない | 変更なし |

### 2.4 トレイ

- メニュー: 状態、ウィンドウを開く、東京のみ、東京＋ソウル、すべて解除、完全終了
- メイン画面の × はアプリを終了せず、トレイに格納する。

### 2.5 保護状態の表示

`ProtectionEvaluator` が、実際の hosts の内容から判定する。

| 表示 | 条件 |
|---|---|
| 状態を確認できません | hosts を読み取れず、現在の設定が分からない |
| 通常モード | 管理ブロックがない |
| 日本サーバー優先 ON / 指定リージョン優先 ON | 管理ブロックが正常に書き込まれている（東京を含む場合は「日本サーバー優先 ON」） |
| 注意（`HostsOutdated`） | 管理ブロックに `0.0.0.0` 以外の宛先がある |

状態は起動時と操作後に確認し、定期的には確認しない。ただし「状態を確認できません」またはサービス未接続の間は 5 秒ごとに再確認し、読み取れたら通常の表示に戻す。

## 3. 処理の流れ

### 3.1 起動

1. 引数に `--wait-for-exit <PID>` があれば、その PID が `DbDServerGuard` プロセスであることを確認のうえ終了を最大 15 秒待つ。
2. `Local\DbDServerGuard_SingleInstance` の Mutex で二重起動を確認する。すでに確保されている場合でも、同一セッションに別の `DbDServerGuard` プロセスが存在しない場合（Mutex の事前占有）は起動を継続する。
3. ユーザー専用データ保存先（`%LOCALAPPDATA%\DbDServerGuard`）から `settings.json`、`matches.json`、`geoip-cache.json` を読み込み、`regions.json`（Program Files 側を優先）を読み込む。`regions.json` を読み込めない場合や検証に失敗した場合は内蔵の定義を使い、画面またはトレイで知らせる。
4. 画面、トレイ、オーバーレイ、2 つのタイマー（1 秒、3 分）を開始し、名前付きパイプ IPC 経由で `DbDServerGuardService` へ接続する（接続先 PID が SCM 登録済みサービスと一致するか検証する）。
5. サービス未接続なら初回セットアップ（配置＋サービス登録＋自動常駐）を 1 画面で案内し、導入済みで自動起動のみ未確認なら初回確認を行う。
6. `AutoPingThreshold` が ON ならバックグラウンドで東京・ソウルの回線キャリブレーションを実行し、並行して待ち時間と稼働状況、AWS リストの順に更新して不明な履歴を再判定する。

`--minimized` を付けると画面を出さずに常駐し、初回の確認ダイアログは出さない。

### 3.2 適用

1. 選択中のリージョンから `BlockPlan` を作る。1 つも選ばれていなければ中止する。
2. 名前付きパイプ IPC（`Apply`）でサービスへ依頼する。サービス側は信頼する `regions.json` でリージョンコードをサニタイズし、ロックを取ってから hosts をバックアップ・書き込み・DNS キャッシュ消去の順に実行する。
3. UI 側で選択リージョンを保存し、返却された最新状態を表示する。

| 結果 `ApplyOutcome` | 意味 |
|---|---|
| `Applied` | 指定どおり適用した |
| `NoRegionSelected` | リージョンが選ばれていない |
| `Cancelled` | 待機中に別の操作が行われ、変更しなかった |
| `Failed` | エラーが発生した |

### 3.3 解除

ロックを取ってから hosts の管理ブロック解除、旧 v1.0.0 由来の FW ルール掃除（残存時のみ）、DNS キャッシュ消去の順に戻す。

解除が実行される契機は次のとおり。

- 画面またはトレイでの解除操作
- DbD の終了（既定 ON）
- アプリの完全終了（既定 OFF）

「hosts を初期状態にリセット」は都度 UAC で実行され、他のソフトが書いた行も含めて Windows の初期内容に置き換える。

### 3.4 hosts の書き換え規則

- 参照先パスは環境変数ではなく Win32 由来の `Environment.SystemDirectory`（`drivers\etc\hosts`）を使う。リパースポイントと 16 MB 超の異常サイズは拒否する。
- 許可リージョンの行はコメントにし、それ以外と `alwaysBlocked` は `0.0.0.0` に向ける。書き込み前に全ホスト名が AWS / GameLift 許可ドメイン形式であることを再検証する。
- 管理ブロックの外に同じホスト名の行があれば、適用時に `#[dsg-disabled] ` を付けて無効にし、解除時に戻す。
- マーカーが 0 行でも 2 行でもない場合は、範囲を特定できないため変更しない。
- ファイルを置き換えず上書きし、アクセス権と読み取り専用属性を保つ。使用中なら 200 ミリ秒間隔で最大 5 回再試行する。
- 書き換え前に `%ProgramData%\DbDServerGuard\hosts-backups` へバックアップを保存する。保存できなければ書き換えない。

### 3.5 1 秒ごとの監視

1. DbD のプロセスを確認する。
   - 起動した: `PromptOnGameLaunch` が ON で保護が無効または状態不明なら、接続モードの選択を表示する。
   - 5 回連続で見つからない: 終了とみなす。`AutoDisableOnGameExit` が ON なら、待機中の適用を取り消して解除する。
2. 接続先ごとの通信量の累計と推定 Ping を受け取って前回から増えた分を求め、必要なら監視を再起動する。
3. 接続の開始と終了を更新し、終了した試合を履歴に記録する。
4. 接続先と推定 Ping を表示し、ロビー中であればオーバーレイを更新し、必要なら警告する。

アプリの起動前から DbD が動いていた場合、選択画面は出さないが、終了は検知する。

### 3.6 接続・ロビー・Ping の判定

| 判定 | 条件 |
|---|---|
| 接続中 | サーバーからの受信を確認した秒数が合計 3 秒以上 |
| 現在の接続として表示 | 接続中で、最後の通信から 8 秒以内 |
| ロビー滞在中（オーバーレイ対象） | 接続中かつマップロード無通信（10 秒以上経過後の 4 秒以上無通信）を経ておらず、継続 150 秒未満 |
| 終了 | 30 秒を超えて通信がない |
| 試合 | 接続中と判定され、継続時間が 4 分以上 |

ポート 7770 はメニューでの Ping 計測に使われるため、監視の対象から外している。アプリの完全終了時は、継続中の接続も試合の条件を満たせば履歴に残す。

推定 Ping は `HandshakeRttEstimator` が送信パケットと応答受信パケットのカーネル QPC タイムスタンプ差から 1–400 ms の往復サンプルを集め、最初の 1 往復から即時表示しつつ最大 7 サンプルの中央値へ収束させる。画面の表示と閾値の判定には、計測値に 5 ms を足したゲーム上の Ping の目安（`GamePing`）を使う。履歴ファイルには計測値のまま保存し、表示するときに換算する。

履歴の合否は、接続を開始した時点の許可リージョンで決める。試合直後に自動解除されても結果は変わらない。

| 合否 `MatchRegionCheck` | 意味 |
|---|---|
| `Allowed` | 許可リージョンだった |
| `OutsideAllowed` | 許可リージョン以外だった |
| `ProtectionOff` | 接続開始時に保護が無効だった |
| `Unknown` | リージョンを特定できなかった。または、接続開始時に保護状態が分からなかった |

指定リージョン通り率は `Allowed` ÷（`Allowed` ＋ `OutsideAllowed`）で計算する。

### 3.7 リージョンの特定と Ping 補正

次の順に調べ、見つかった時点で終わる。

1. AWS 公式リスト（`GLOBAL` を除き、最も範囲の狭いもの）
2. 7 日以内の判定結果のキャッシュ（最大 1000 件）
3. 逆引き DNS
4. HTTPS GeoIP（`freeipapi.com` を優先し、失敗時や AWS 本社 WHOIS のみの応答時は `ipwho.is` / `get.geojs.io` へフォールバック）の位置情報から推定（パブリック IPv4 のみ照会）

3 と 4 は画面を止めずに実行し、失敗時は 30 秒から最大 600 秒まで間隔を延ばして再試行する。

さらに AWS の共有 `GLOBAL` プール（`54.115.x.x` など）で東京（`ap-northeast-1`）または不明と誤判定されたサーバーについて、ゲーム上の Ping が `HighPingThresholdMs` 以上の場合は、韓国（`ap-northeast-2`）へ補正する（すでに東京以外の海外リージョンと確定している場合は維持する）。

### 3.8 回線自動キャリブレーション

`RegionPingCalibratorService` と `PingThresholdCalibrator` が、各家庭の回線速度に合わせて `HighPingThresholdMs` を自動調整する。

1. `hosts` ブロックの影響を避けるため、暗号乱数 Transaction ID を用いた DNS A クエリを直接 `1.1.1.1` / `8.8.8.8` へ送り、`gamelift-ping.ap-northeast-1.api.aws` と `gamelift-ping.ap-northeast-2.api.aws` のパブリック IPv4 アドレスを引く。
2. 取得した東京・ソウルの IP の UDP 7770 へ 3 回ずつ計測パケットを送り、中央値を実測 Ping とする。
3. 閾値は 35 ms を基準とし、東京の計測値が 20 ms を超えた分を上乗せする（上限 200 ms）。例: 東京 17 ms なら 35 ms、38 ms なら 53 ms。ソウルのほうが近い回線（九州など）では閾値に届かず、Ping だけでは韓国を見分けられないため、その旨を表示する。
4. ユーザーが手動で閾値を書き換えた場合は `AutoPingThreshold` を自動で OFF にし、上書きを防ぐ。

### 3.9 警告とロビーオーバーレイ

指定外リージョンと不明リージョンの警告は、優先設定が有効で許可リージョンが分かるときだけ判定する。高 Ping 警告（`WarnOnHighPing`）は設定の ON / OFF にかかわらず閾値以上で判定する。

| 状況 | 画面・オーバーレイ | 音とトレイ通知 |
|---|---|---|
| 許可リージョン以外（Ping 補正による韓国判定を含む） | 赤いバナー・赤枠オーバーレイ | 出す（既定 ON） |
| 許可リージョン内または保護 OFF で高 Ping | 赤いバナー・赤枠オーバーレイ | 出す（`WarnOnHighPing` 既定 ON） |
| 特定できないまま 4 秒以上 | 黄色いバナー・青枠（計測中）または緑枠オーバーレイ | 出さない（設定で変更可） |

音と通知は、同じ接続につき 1 回だけ出す。ロビーオーバーレイは `WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE` を設定し、ゲーム操作やフォーカスを奪わない。

### 3.10 パケット監視の維持

- 第一優先で Windows カーネル ETW（`Microsoft-Windows-Kernel-Network`、IPv4 キーワード `0x10`、Event 42 Send / Event 43 Recv）を使う。NIC のハードウェアオフロードの影響を受けずに送受信と QPC 高精度タイムスタンプを取得できる。
- ETW の開始に失敗した場合のみ、ゲートウェイのある有効な IPv4 アドレスごとの Raw Socket（`SIO_RCVALL`）へフォールバックする。
- 異常停止時は 5、10、20、40、60 秒と間隔を延ばして再起動する。
- ネットワークの変更後は 2 秒待ち、Raw Socket 運用中にアドレスが変わっていれば再起動する。スリープ復帰後は必ず再起動する。

### 3.11 自動起動

登録できるのは、管理者以外が書き換えられない場所の exe だけである。それ以外で実行中の場合は、確認のうえ `C:\Program Files\DbDServerGuard` へ厳密なホワイトリストに一致するファイルだけを配置し、再帰的に所有者・ACL を強化し、安全性を再検査してから登録する。詳しい流れは [ADR-002](ADR-002-autostart.md) にある。

## 4. クラス

### 4.1 App

| クラス | 役割 |
|---|---|
| `App` | 起動引数、二重起動の防止（Mutex 占有耐性付き）、テーマの切り替え |
| `MainWindow` | 画面の操作、タイマー、簡易 NW ダッシュボード、オーバーレイ制御、IPC 呼び出し |
| `MainWindow`（`MainWindow.Startup.cs`） | 通常権限自動起動の登録・解除、バックグラウンド機能のセットアップ・削除 |
| `LobbyOverlayWindow` | ロビー滞在中の透過・クリックスルー Ping オーバーレイ |
| `RegionsJsonEditorWindow` | 構文・ホスト名検証付きの `regions.json` 内蔵エディタ |
| `HowItWorksWindow` | 仕組み図（WPF ベクター）と動作要件・注意点の 2 タブ画面 |
| `LaunchPromptWindow`、`FirstRunStartupWindow` | 起動時モード確認・初回セットアップ／常駐確認ダイアログ |
| `AssemblySecurityAttributes` | アセンブリ全体の DLL 検索パスを `System32` に固定 |
| `RegionItemViewModel`、`HistoryRowViewModel` | 一覧に表示する 1 行分のデータ |

### 4.2 Service / App Services

| クラス | 役割 |
|---|---|
| `ServiceRuntime`、`IpcPipeServer`、`IpcCommandHandler` | LocalSystem サービス本体、名前付きパイプ IPC サーバー、固定コマンド処理 |
| `ServiceInstaller` | ホワイトリストによる Program Files 配置、Windows サービス登録・削除、都度 UAC 管理操作 |
| `ProtectionEngine` | hosts 適用・解除・DNS フラッシュ、AWS リスト更新の一貫制御 |
| `WindowsHostsService` | hosts の安全な読み書き、バックアップ、DNS キャッシュの消去 |
| `LegacyFirewallCleanup` | 旧 v1.0.0 由来の FW ルール残存時のみ削除するクリーンアップ専用ヘルパー |
| `UdpPacketSniffer`、`EtwUdpSniffer` | カーネル ETW 優先・RawSocket フォールバックの UDP 監視制御、接続先ごとの累計、RTT 計測 |
| `DiagnosticsService` | セルフチェックの実行と結果の作成 |
| `ServiceIpcClient` | UI 側の名前付きパイプ IPC クライアント（SCM PID 検証付き）と都度 UAC 起動口 |
| `ServerRegionResolver` | AWS リスト・PTR・HTTPS GeoIP（`freeipapi.com` 優先）によるリージョン特定とキャッシュ管理 |
| `RegionPingCalibratorService` | 直接 DNS＋UDP 7770 実測による東京・ソウル基準 Ping 計測 |
| `GameProcessWatcher` | DbD プロセス（Steam / EGS / WinGDK）の有無を確認 |
| `UserRunStartupService` | 通常権限のログオン自動起動（`HKCU\Run`）の確認・登録・削除 |
| `ProtectedLocationChecker`、`ProtectedDataDirectory` | 配置先・ProgramData の所有者・ACL・リパースポイント検証と強化 |

### 4.3 Core

| クラス | 役割 |
|---|---|
| `RegionCatalog` | `regions.json` の読み込み、ホスト名・コード検証、表示名 |
| `L`、`LocalizationContext`、`Languages` | 文言の翻訳と地域名の差し込み（[ADR-006](ADR-006-localization.md)） |
| `RegionPreference` | 優先リージョンと予備リージョンの組 |
| `BlockPlan`、`ProtectionEvaluator` | 許可リージョン計画と hosts 状態からの保護判定 |
| `ApplyNotification` | 適用結果に応じた通知文 |
| `HostsBlockEngine` | 管理ブロックの作成（ホスト名再検証付き）、読み取り、差し替え |
| `AwsIpRanges` | AWS リストのサイズ上限付き取得、解析、地域検索 |
| `NetworkDashboardBuilder` | 3 ノード簡易 NW ダッシュボードの状態・配色生成 |
| `UdpPacketParser`、`EtwUdpPayloadParser` | Raw IPv4 UDP / ETW ペイロードの解析とパブリック IPv4・ゲームポート判定 |
| `HandshakeRttEstimator` | UDP 送受信ペアリングによるハンドシェイク RTT 中央値推定 |
| `PingThresholdCalibrator` | 優先・予備リージョンの実測値からの最適閾値算出、DNS A クエリ生成と応答解析 |
| `MatchTracker`、`LiveServerConnection` | 接続の開始、ロビー判定、継続、終了の追跡 |
| `MatchHistoryStore`、`MatchHistoryEntry` | 履歴の保存、合否、集計 |
| `GameLifecycleTracker` | DbD の起動と終了の判定 |
| `CaptureHealth`、`CaptureRestartPolicy` | 監視の異常判定と再起動の時期 |
| `GeoIpRegionMapper` | HTTPS GeoIP 応答のサニタイズ解析、AWS 本社 WHOIS 除外、Ping 補正 |
| `DeadByQueueClient` | 稼働状況と待ち時間のサイズ上限付き取得 |
| `IpcMessages`、`IpcFraming` | IPC リクエスト／レスポンス DTO、固定コマンド定数、長さプレフィックス付き送受信 |
| `AppSettings`、`LocalPathValidator` | 設定の安全な読み書き、ローカルパス検証 |
| `SafeFileIo` | リパースポイント拒否、乱数一時ファイルによる原子的保存、サイズ上限付き読み込み |
| `BoundedHttp` | `Content-Length` とストリーム実測の両面で上限を守る HTTP 読み取り |

### 4.4 適用時の呼び出し関係

```text
MainWindow（通常権限 UI）
  └─ ServiceIpcClient.ApplyAsync（名前付きパイプ IPC + SCM PID 検証）
       └─ IpcCommandHandler.HandleApplyAsync（LocalSystem サービス）
            └─ ProtectionEngine.ApplyAsync
                 └─ WindowsHostsService（SystemDirectory 参照・バックアップ・DNS フラッシュ）
                      └─ HostsBlockEngine（ホスト名検証付きブロック生成）
```

## 5. 保存データ

### 5.1 保存先

サービス専用データ（`aws-ip-ranges.json`・`hosts-backups`・`last-lobby-packets.log`）は管理者・SYSTEM のみ書き込み可能な `%ProgramData%\DbDServerGuard` に、UI 専用データ（`settings.json`・`matches.json`・`geoip-cache.json`）は通常権限の `%LOCALAPPDATA%\DbDServerGuard` に UTF-8 で保存する。

| ファイル | 内容 | 上限・期限 |
|---|---|---|
| `settings.json` | 設定 | 読み込み上限 256 KB |
| `matches.json` | 試合の履歴 | 新しい順に 100 件（読み込み上限 2 MB） |
| `geoip-cache.json` | 特定したリージョン | 7 日・最大 1000 件（読み込み上限 1 MB） |
| `aws-ip-ranges.json`、`.etag` | AWS 公式リストと更新確認用の値 | サービス起動時に更新（上限 16 MB） |
| `hosts-backups\hosts-<日時>-<ハッシュ>.bak` | 書き換え前の hosts | 20 件。同じ内容は 1 件だけ |
| `last-lobby-packets.log` | 直近接続の最初の 30 パケットの診断トレース | 接続ごとに上書き（30 行） |

書き込みはすべて `SafeFileIo` によりリパースポイントを拒否したうえで、乱数名の一時ファイルへ `CreateNew` で書いてから原子的に置換する。設定と履歴が壊れていて読めない場合は初期状態で始める。

### 5.2 settings.json

| 項目 | 型 | 既定値 | 内容 |
|---|---|---|---|
| `Language` | 文字列 | Windows の表示言語 | 画面の言語（`ja` / `ko`）。項目がない旧版の設定は `ja` として読む |
| `PrimaryRegion` | 文字列または null | 言語による | 優先リージョン（日本語は東京、韓国語はソウル） |
| `BackupRegion` | 文字列または null | 言語による | 過疎時に足す予備のリージョン（日本語はソウル、韓国語は東京） |
| `SelectedRegions` | 文字列の配列 | 優先リージョンのみ | 許可リージョン |
| `StartupPromptShown` | 真偽 | `false` | 自動起動の初回確認が済んだか |
| `PromptOnGameLaunch` | 真偽 | `true` | DbD 起動時に接続モードを尋ねるか |
| `AutoDisableOnGameExit` | 真偽 | `true` | DbD 終了時に解除するか |
| `AutoDisableOnAppExit` | 真偽 | `false` | アプリ終了時に解除するか |
| `WarnOnForeignLobby` | 真偽 | `true` | 指定外への接続を通知するか |
| `WarnSoundEnabled` | 真偽 | `true` | 通知時に音を鳴らすか |
| `WarnOnUnknownRegion` | 真偽 | `false` | 特定できない接続も通知するか |
| `WarnOnHighPing` | 真偽 | `true` | 閾値以上の高 Ping を予備リージョンへ補正・警告するか |
| `AutoPingThreshold` | 真偽 | `true` | 起動時に優先・予備リージョンを実測して閾値を自動調整するか |
| `HighPingThresholdMs` | 整数 | `35` | 高 Ping 警告・予備リージョン補正の閾値（ゲーム上の Ping、ms 以上） |
| `PingThresholdVersion` | 整数 | `1` | 閾値の基準の版。`0`（項目なし）は計測値基準の旧設定で、読み込み時に換算する |
| `MeasuredPrimaryPingMs` | 整数または null | `null` | 直近の優先リージョンの Ping 実測値 |
| `MeasuredBackupPingMs` | 整数または null | `null` | 直近の予備リージョンの Ping 実測値 |
| `ShowLobbyOverlay` | 真偽 | `true` | ロビー中に透過 Ping オーバーレイを表示するか |
| `OverlayPosition` | 文字列 | `"TopRight"` | オーバーレイ表示位置（`TopRight` / `TopLeft` / `BottomRight` / `BottomLeft`） |
| `DarkTheme` | 真偽 | `true` | ダークテーマ |

自動起動の ON / OFF はここに保存せず、`HKCU\Software\Microsoft\Windows\CurrentVersion\Run` の登録状態から判断する。

### 5.3 matches.json

`Matches` 配列に、1 試合ごとに次の項目を保存する。

| 項目 | 型 | 内容 |
|---|---|---|
| `StartedUnixSeconds` | 整数 | 接続開始日時（Unix 秒、UTC） |
| `DurationSeconds` | 整数 | 継続秒数 |
| `ServerIp` | 文字列 | 接続先の IPv4 アドレス |
| `RegionCode` | 文字列または null | 特定したリージョン |
| `EstimatedPingMs` | 整数または null | 推定 Ping（ms） |
| `IsGlobalAccelerator` | 真偽 | AWS Global Accelerator の範囲か |
| `Check` | 文字列 | 合否（3.6 を参照） |
| `AllowedRegions` | 文字列の配列または null | 接続開始時の許可リージョン |

`AllowedRegions` がない古い「判定不能」の履歴は、後からリージョンが分かっても合否を推測しない。

### 5.4 geoip-cache.json

IP アドレスをキーとし、`RegionCode`、`FallbackLabel`（制御文字除去・最大 64 文字の国と都市）、`CachedAtUnixSeconds` を保存する。

### 5.5 regions.json

exe と同じフォルダに置く。ほかの場所は探さない。

ファイルがない場合や、JSON の誤り、`code` や `hosts` の欠落、`nameJa` や `group` の null、不正なホスト名（改行・空白・`#`・許可外ドメイン）がある場合は、ビルド時にアプリへ組み込んだ同じ内容の定義を使う。壊れたファイルは書き換えない。アプリ内の「regions.json を開く」から内蔵エディタで検証しながら編集・保存できる。

| 項目 | 内容 |
|---|---|
| `regions[]` | 選択できる 15 リージョン。`code`、`nameJa`、`group`、`hosts[]` を持つ |
| `alwaysBlocked[]` | 適用中は常に制限する 10 リージョン。`code`、`hosts[]` を持つ |

### 5.6 Windows に残す変更

| 場所 | 内容 | 取り除き方 |
|---|---|---|
| hosts | 管理ブロック、無効にした競合行 | 解除 |
| Windows サービス | `DbDServerGuardService`（LocalSystem・自動起動） | 「サービスを削除」または `scripts\uninstall.ps1` |
| レジストリ `HKCU\...\Run` | 値 `DbDServerGuard`（通常権限の自動起動） | 自動起動を OFF |
| `C:\Program Files\DbDServerGuard` | 配置した UI・サービス・`regions.json` | サービス削除・アプリ終了後に手動で削除 |
| `C:\ProgramData\DbDServerGuard` | サービス専用の hosts バックアップ・AWS キャッシュ | サービス削除後に手動で削除 |
| `%LOCALAPPDATA%\DbDServerGuard` | UI 専用の `settings.json`・`matches.json`・`geoip-cache.json` | アプリ終了後に手動で削除 |

## 6. 外部通信

すべての HTTP 通信は HTTPS を使用し、`BoundedHttp` によるサイズ上限を設ける。

| 接続先 | プロトコル / 上限 | 目的 | 送る情報 | 時期 |
|---|---|---|---|---|
| `ip-ranges.amazonaws.com` | HTTPS / 16 MB | AWS リスト（地域判定用） | 更新確認用の ETag | サービス起動時 |
| `api2.deadbyqueue.com`、`api.deadbyqueue.com` | HTTPS / 512 KB（待ち時間は 16 KB） | 稼働状況、東京の待ち時間 | リージョン名（英数字・ハイフンのみ） | 起動時、3 分ごと、手動更新 |
| `freeipapi.com`、`ipwho.is`、`get.geojs.io` | HTTPS / 32 KB | リージョンの推定 | 接続先サーバーのパブリック IPv4 | 他の方法で特定できないとき |
| `1.1.1.1`、`8.8.8.8`（UDP 53） | DNS（乱数 TxID） | 東京・ソウル計測用 IP 解決 | `gamelift-ping.ap-northeast-{1,2}.api.aws` | 起動時・手動キャリブレーション時 |
| 東京・ソウル GameLift Ping Beacon（UDP 7770） | UDP | 回線基準 Ping の実測 | 固定の短い計測ペイロード | 起動時・手動キャリブレーション時 |
| `github.com` | HTTPS / 16 KB（zip は 400 MB） | 新しい版の確認とダウンロード | なし | 起動時、24 時間ごと、手動。zip は利用者が押したときだけ |
| 設定済みの DNS サーバー | OS DNS | 逆引き、セルフチェック | IP アドレスまたはホスト名 | 特定できないとき、診断時 |

## 7. セキュリティ設計と既知の制約

### 7.1 実装済みの主なセキュリティ対策

詳細は [ADR-003](ADR-003-security-hardening.md)、[ADR-004](ADR-004-privilege-separation.md)、[ADR-005](ADR-005-hosts-and-overlay-focus.md) を参照。

- **権限分離とプロファイラ注入対策**: UI は通常権限（`asInvoker`）、特権処理は `LocalSystem` サービスへ分離し、ユーザー環境変数（`CORECLR_ENABLE_PROFILING` 等）が昇格プロセスへ引き継がれない構造にした。さらに `StartupHookSupport=false` と `EnableUnsafeBinaryFormatterSerialization=false` を両プロジェクトに設定している。
- **名前付きパイプ IPC の信頼境界**: `PipeSecurity` は `SYSTEM`/`Administrators` フルコントロール＋`INTERACTIVE` 読み書きのみ（`CreateNewInstance` なし）。64 KB 上限・タイムアウト・7 種の固定コマンドホワイトリストを強制し、破壊的操作は IPC から受け付けない。
- **データ保存先の完全分離**: サービスは `%ProgramData%\DbDServerGuard` のみ、UI は `%LOCALAPPDATA%\DbDServerGuard` のみを扱い、共有書き込みフォルダを排除した。`SafeFileIo` でリパースポイント経由のファイル操作を防ぐ。
- **hosts インジェクション・DLL 読み込み保護**: `regions.json` の読込時と `hosts` ブロック生成時の双方で AWS / GameLift 許可ドメインのみ許可し、アセンブリ属性で P/Invoke の DLL 検索パスを `System32` に固定する。
- **ETW メモリ安全性と通信防御**: ETW コールバックデリゲートの `readonly` 固定・スレッド終了待機・`try/catch`、GeoIP の HTTPS 化、全 HTTP のサイズ上限と全体タイムアウト（`BoundedHttp`）、DNS 暗号乱数 TxID・プライベート IP 除外を備える。

### 7.2 既知の制約

- **IPv4 のみ:** 接続監視および hosts の制限はいずれも IPv4 を対象とする。
- **状態の表示:** ほかのソフトが hosts を変更しても、次の操作までは表示に反映されない。
- **hosts の復元:** 改行コード（CRLF と LF）が混在するファイルでは、解除後に CRLF へ統一されるため元と完全には一致しない（末尾改行の有無は保持する）。
- **試合の判定:** 継続時間で区別するため、4 分以上待ったロビーも試合として記録される。
- **位置情報による推定:** 日本国内の IP はすべて東京とみなす（ただし高 Ping 時は閾値補正により韓国判定へ切り替える）。
- **オーバーレイ表示:** フルスクリーン排他モードでは他ウィンドウが隠れるため、DbD 側はボーダーレスウィンドウを推奨する。

## 8. テスト

```powershell
dotnet run --project tests\DbDServerGuard.Tests\DbDServerGuard.Tests.csproj
```

自作のテストランナーを使う。`dotnet test` では実行されない。2026-12-28 時点で 76 件すべて通過している。

| ファイル | 対象 |
|---|---|
| `Program.cs` | Core の基本動作、ETW ペイロード・構造体サイズ、RTT 推定、Ping 補正、自動キャリブレーション、3 ノードダッシュボード |
| `RegressionTests.cs` | 過去の不具合、配置、適用・解除と旧 FW 掃除、バックアップ、状態判定、タイムアウト・環境変数ガード |
| `SecurityTests.cs` | 脆弱性診断 12 項目のセキュリティ回帰テスト |
| `PrivilegeSeparationTests.cs` | IPC フレーミング・ホワイトリスト・名前付きパイプ往復・PipeSecurity ACL・`asInvoker`・`HKCU\Run` |

テストでは一時フォルダの hosts を使い、PC の設定は変更しない。実際の hosts、カーネル ETW 監視、Windows サービス登録・稼働、画面操作は自動テストの対象外であり、管理者権限で手動確認する。
