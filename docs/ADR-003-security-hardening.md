# ADR-003: 管理者権限常駐アプリとしてのセキュリティ強化

> 補足（2026-12-28）: 本 ADR のうち、管理者常駐の前提は [ADR-004](ADR-004-privilege-separation.md) で権限分離へ移行し、FW 厳格モードと `GameExePickerWindow` に関する部分は [ADR-005](ADR-005-hosts-and-overlay-focus.md) により廃止されました。

- ステータス: 実装済み（全 12 項目・セキュリティ回帰テスト通過）
- 作成日: 2026-12-28

## 背景
DbDServerGuard は `hosts` 編集、Windows ファイアウォール操作、カーネル ETW 監視のため常に管理者権限（`requireAdministrator`、自動起動時は `HighestAvailable`）で動作する。2026-12-28 の脆弱性診断により、一般ユーザー権限のプロセスから管理者権限プロセスへ干渉できる経路（ユーザー書き込み可能フォルダへのファイル操作、管理者プロセスからのシェル実行・`OpenFileDialog`、`regions.json` 経由の `hosts` 注入、DLL 検索パス未固定など）や、ETW ネイティブコールバック寿命、平文 HTTP 通信、受信サイズ上限の欠如が判明した。

## 決定
1. **ランタイムデータの保存先を `%LOCALAPPDATA%` から `%ProgramData%\DbDServerGuard` へ移行する**
   - `%LOCALAPPDATA%` は一般ユーザーが親フォルダごとリネーム・ジャンクション差し替えできるため、管理者権限でのファイル書き込みやバックアップ削除（`File.Delete`）が任意ファイル上書き・削除の踏み台になり得る。
   - 保存先を `%ProgramData%\DbDServerGuard` へ移し、所有者 `Administrators`・Administrators / SYSTEM のみフルコントロールの ACL を設定する。さらに `SafeFileIo` でリパースポイント拒否と乱数一時ファイル（`FileMode.CreateNew`）による原子的置換を徹底する。
   - 既存利用者の設定と履歴を失わないよう、初回起動時に旧 `%LOCALAPPDATA%\DbDServerGuard` から `settings.json` と `matches.json` のみをリパースポイント検査・JSON 検証付きで一度だけ移行する。
2. **`UseShellExecute = true` と管理者権限での `OpenFileDialog` を廃止する**
   - 管理者プロセスから `.json` を `UseShellExecute = true` で開くと `HKCU` のファイル関連付け経由で任意アプリが管理者起動し得る。また `OpenFileDialog` はシェル拡張を管理者プロセス内へ読み込む。
   - それぞれ内蔵の WPF ダイアログ（`RegionsJsonEditorWindow`、`GameExePickerWindow`）に置き換え、外部プロセス起動とシェル拡張読み込みを排除する。
3. **`regions.json` のホスト名を AWS / GameLift 許可ドメインに限定する**
   - 改行・空白・`#` の混入による `hosts` インジェクションや、OS 更新ドメイン等の誤遮断を防ぐため、`RegionCatalog.Parse` と `HostsBlockEngine.RenderBlock` の双方で RFC 準拠ホスト名かつ `.amazonaws.com` / `.amazonaws.com.cn` / `.api.aws` のみ許可する。
4. **DLL 検索パスの固定と `AppInstaller` の厳密なホワイトリスト化**
   - `dnsapi.dll` 等のサイドローディングを防ぐため、アセンブリ属性で `DefaultDllImportSearchPaths(DllImportSearchPath.System32)` を指定する。
   - `AppInstaller` のコピー対象を前方・後方一致から公式ファイル名の厳密なホワイトリストへ変更し、配置前検証と配置後 ACL 強化を加える。
5. **ETW コールバック寿命の固定とスレッド終了待機**
   - `EtwUdpSniffer` のコールバックデリゲートを `readonly` で固定保持し、`Stop()` で `ProcessTrace` スレッドの終了を待ち、`OnEventRecord` を `try/catch` で囲むことで GC 解放や例外によるネイティブクラッシュを防ぐ。
6. **外部通信の HTTPS 統一・サイズ上限・パス検証・Mutex 保護**
   - GeoIP を平文 `http://ip-api.com` から HTTPS（`ipwho.is` / `get.geojs.io`）へ移行し、すべての HTTP 取得に `BoundedHttp` のサイズ上限を設ける。
   - 直接 DNS クエリの Transaction ID を `RandomNumberGenerator` で生成し、解決 IP はパブリック IPv4 のみ採用する。
   - `GameLocator` で UNC・デバイスパス・リパースポイントを拒否して NTLM 認証漏洩を防ぎ、`WindowsHostsService` は `Environment.SystemDirectory` を参照する。
   - 単一起動 Mutex を `Local\` にし、アクセス拒否捕捉と実プロセス確認を組み合わせて Mutex 事前占有による起動妨害を防ぐ。

## トレードオフ・影響
- `%ProgramData%\DbDServerGuard` は一般ユーザー権限のエクスプローラーやエディタから直接閲覧・編集できなくなるが、アプリの設定画面と内蔵エディタから安全に操作できる。
- `regions.json` に AWS 以外の任意ドメインを追加する用途は非対応となる（本アプリの目的である DbD / GameLift 制御に特化した安全策として割り切る）。
- 内蔵の `.exe` ピッカーは標準のファイル選択ダイアログより簡素だが、DbD 実行ファイルは Steam / Epic から自動検出されるため実用上の負担は小さい。


## 追補（2026-12-28）: 環境変数経由のコード注入対策

脆弱性診断（`docs/security-review-2026-12-28.md`）で、昇格して自動起動するプロセスが標準ユーザーの環境変数（`DOTNET_STARTUP_HOOKS` 等）経由で任意 DLL を読み込まされ得ることを確認した。対策として次を追加:

- **ランタイム設定の硬化**（`DbDServerGuard.App.csproj`）
  - `StartupHookSupport=false` → runtimeconfig の `System.StartupHookProvider.IsSupported:false`。`DOTNET_STARTUP_HOOKS` を `Main` 実行前にランタイムが無視する。埋め込み設定は読み取り専用の配置先（Program Files）にあり改変できない。
  - `EnableUnsafeBinaryFormatterSerialization=false` を明示。
- **`EnvironmentGuard`**（`Services/EnvironmentGuard.cs`）: 起動直後に危険な `DOTNET_*`/`CORECLR_*`/`COR_*`/`COMPLUS_*` を検出し、除去したクリーン環境で自身を再起動（多層防御）。

**残る限界と今後**: プロファイラが一過性の親プロセスへ `Main` 前にアタッチする経路は管理コードから完全には防げない。将来的な根本対策候補は (B) SYSTEM サービス化してクリーン環境で起動、(C) 非昇格起動＋必要時のみ昇格。.NET 8 の EOL（#3）に合わせた .NET 10 移行時に併せて検討する。
