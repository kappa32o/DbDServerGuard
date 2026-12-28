# ADR-004: 権限分離（通常権限 WPF UI ＋ LocalSystem Windows サービス）

> 補足（2026-12-28）: 本 ADR に含まれる Windows ファイアウォール操作および `CustomGameExePath` の IPC 検証に関する決定は [ADR-005](ADR-005-hosts-and-overlay-focus.md) により廃止されました。

- ステータス: 実装済み（2026-12-28）
- 作成日: 2026-12-28
- 関連: [ADR-002 自動起動](ADR-002-autostart.md)、[ADR-003 セキュリティ強化](ADR-003-security-hardening.md)、[脆弱性診断レポート](security-review-2026-12-28.md)

## 背景
`StartupHookSupport=false` により `DOTNET_STARTUP_HOOKS` はランタイム層で遮断できたものの、対話ユーザーのトークン（`InteractiveToken`）＋最上位特権（`HighestAvailable`）で .NET アプリを起動する構造では、ユーザー環境変数（`CORECLR_ENABLE_PROFILING`、`CORECLR_PROFILER_PATH` 等）が管理コード実行前に `coreclr.dll` へ読み込まれる経路を完全には塞げない。

## 決定
1. **通常権限の WPF UI（`DbDServerGuard.exe`）と `LocalSystem` の Windows サービス（`DbDServerGuard.Service.exe`）に分離する**
   - UI は `app.manifest` を `asInvoker` とし、画面・トレイ・オーバーレイ・DbD プロセス監視・Dead by Queue・HTTPS GeoIP・回線キャリブレーションを担当する。
   - サービスは Session 0 の `LocalSystem` として自動起動し、`hosts`・Windows ファイアウォール・AWS `ip-ranges.json` 取得・カーネル ETW / RawSocket 監視のみを担当する。`LocalSystem` はユーザーの `HKCU\Environment` を一切引き継がないため、プロファイラ環境変数経由の権限昇格が構造的に不可能になる。
2. **外部 NuGet ゼロを維持し、`advapi32.dll` SCM API でサービスホストを実装する**
   - `StartServiceCtrlDispatcherW` / `RegisterServiceCtrlHandlerExW` / `SetServiceStatus` の 3 API のみで Windows サービスを実装し、`SERVICE_CONTROL_POWEREVENT` により Session 0 でもスリープ復帰を直接検知する。
3. **名前付きパイプ（`DbDServerGuard_Service_v1`）を厳格な信頼境界として設計する**
   - `PipeSecurity` は `SYSTEM`・`Administrators` にフルコントロール、ローカル対話ユーザー（`INTERACTIVE` / `S-1-5-4`）に読み書きのみを許可し、`CreateNewInstance` を与えない（パイプ乗っ取り防止）。
   - 64 KB 上限・タイムアウト付きフレーミング（`IpcFraming`）と 8 種の固定コマンドホワイトリストのみを受け付ける。
   - IPC 経由の `CustomGameExePath` は公式 DbD 実行ファイル 3 種（Steam / EGS / WinGDK）と一致するローカル絶対パスのみ許可し、非 DbD 実行ファイルへの FW 適用を拒否する。
   - 破壊的操作（`hosts` 初期リセット、`regions.json` の `Program Files` 保存、サービス導入／削除）は IPC に含めず、都度 UAC（`Verb = "runas"`）でのみ実行する。
4. **データ保存先を完全に分離し、通常権限の自動起動（`HKCU\Run`）へ移行する**
   - サービスは `%ProgramData%\DbDServerGuard` のみ、UI は `%LOCALAPPDATA%\DbDServerGuard` のみを読み書きし、共有書き込みフォルダをなくす。
   - ログオン自動起動は通常権限の `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` を使い、旧タスクスケジューラ（`HighestAvailable`）はサービス導入時に自動削除する。

## トレードオフ・影響
- 配布物は `DbDServerGuard.exe` と `DbDServerGuard.Service.exe` の 2 バイナリ構成になるが、初回セットアップ後は通常起動・ログオン自動常駐ともに UAC ダイアログが一切出なくなる。
- `regions.json` の保存と `hosts` 初期リセットはボタンを押したときだけ個別に UAC 承認が必要になる。
