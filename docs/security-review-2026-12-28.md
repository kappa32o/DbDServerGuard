# 脆弱性診断レポート（2026-12-28 / Claude 実施）

- 対象: 2026-12-28 のセキュリティ強化（[ADR-002](ADR-002-autostart.md) / [ADR-003](ADR-003-security-hardening.md)）反映後のコードと、`C:\Program Files\DbDServerGuard` の配置済みアプリ
- 方法: ソース精読と、一般ユーザー権限での実機再現（コードは変更していない）
- 総評: ファイル差し替え対策（所有者・ACL・リパースポイント・ホワイトリスト）は妥当に実装され、`%ProgramData%` と `Program Files` への書き込みは実際に拒否された。一方で、**管理者権限への昇格を防ぐという目的そのものが、環境変数経由でまだ破れる。**

## まとめ（深刻度順）

| # | 深刻度 | 内容 | 状態 |
|---|---|---|---|
| 1 | 重大 | 環境変数（`DOTNET_STARTUP_HOOKS` 等）で、昇格した自動起動プロセスに任意DLLを読み込める | 実機で再現 |
| 2 | 高 | `BoundedHttp` が `HttpClient.Timeout` を無視し、遅い/悪意ある応答で無期限ハングする | 実機で再現 |
| 3 | 中 | 自己完結版が、サポート終了（2026-11-10）の .NET 8 ランタイムを同梱する | 確認済み |
| 4 | 低 | 配置済みアプリが中間ビルドのままで、`EnableUnsafeBinaryFormatterSerialization=true` を含む | 確認済み |

---

## 1.【重大】環境変数によるコード注入で権限昇格（ADR の目的が未達）

### 事実
自動起動タスクは、対話ユーザーのトークン（`InteractiveToken`）＋`HighestAvailable` でログオン時に起動する。このとき、プロセスは**一般ユーザーが自由に設定できるユーザー環境変数を引き継ぐ**。.NET ランタイムは `DOTNET_STARTUP_HOOKS` で指定されたアセンブリを `Main` より前に読み込むため、一般ユーザーが次を仕込むだけで、次回ログオン時に管理者権限で任意コードが走る。

### 再現（この診断で実施）
一般ユーザー権限のまま、ユーザー環境変数に攻撃用DLLを指定して配置済みアプリを起動したところ、DLL が読み込まれて実行された。

```
HOOK RAN in C:\Program Files\DbDServerGuard\DbDServerGuard.exe
```

- ファイルは一切書き換えていない（`Program Files` への書き込みは拒否されたまま）。ACL 対策を回避して昇格できることを意味する。
- `DOTNET_STARTUP_HOOKS` は一例で、プロファイラ系（`CORECLR_ENABLE_PROFILING` + `CORECLR_PROFILER_PATH`）や `DOTNET_ADDITIONAL_DEPS` なども同種の経路。
- 影響は ADR-002/003 が守ろうとした「UAC なしの昇格を防ぐ」そのもの。ファイル差し替えを塞いでも、環境変数経路が残っていると目的を達成できない。

### 根本原因
「ユーザーのログオンセッションから、そのユーザーの環境を引き継いだまま昇格起動する」構造自体が、ユーザー環境変数という信頼できない入力に依存している。`StartupHookSupport=false`（runtimeconfig）で startup hook だけは塞げるが、プロファイラ経路は別途残るため、一本では閉じない。

### 対応の方向性（要判断）
いずれも設計判断を伴うため、まず方針を決めたい。
1. 自動起動プロセスの起動直後に、危険な環境変数（`DOTNET_*` / `CORECLR_*` / `COR_*` / `COMPlus_*`）の有無を検査し、設定されていたら昇格実行を中止する。簡易だが完全ではない。
2. タスクを対話ユーザーではなく `SYSTEM`／専用サービスアカウントで実行し、クリーンな環境で起動する。堅いが、UI 常駐との両立に設計変更が要る。
3. 「UAC なしの自動昇格」をやめ、通常権限で常駐し、hosts/FW 操作時だけ昇格する（別プロセス/サービス分離）。最も安全だが影響大。

---

## 2.【高】BoundedHttp がタイムアウトを無視し無期限ハングする

### 事実
`BoundedHttp` はサイズ上限（DoS 対策）のために `HttpCompletionOption.ResponseHeadersRead` でヘッダだけ先に受け取り、本文を自前のループで読む。`HttpClient.Timeout` は**ヘッダ受信までしか効かない**ため、本文をゆっくり送り続ける（または送らない）サーバーに対して、本文読み取りが永久に止まる。

### 再現（この診断で実施）
`Timeout = 1秒` の `HttpClient` で、本文を返さないローカルサーバーへアクセスした結果。

```
GetStringAsync (old): finished: Canceled          ← 標準APIは1秒で中断
BoundedHttp (new):    STILL WAITING after 8s (Timeout=1s)  ← 8秒待っても止まらない
```

- 影響を受ける呼び出し: AWS IP リスト、Dead by Queue、GeoIP（`ipwho.is` / `get.geojs.io`）。
- GeoIP とキュー取得には呼び出し側で5秒の `CancelAfter` があるため実害は限定的だが、AWS リスト更新（`RefreshAsync`）は `CancellationToken` 無しで呼ばれる経路があり、ここで固まると厳格モードの適用がハングし得る。
- 今回のセキュリティ強化で新規に入ったコードの回帰。皮肉にも DoS 対策の実装が別の DoS（ハング）を生んでいる。

### 対応の方向性
各呼び出しに実効的なタイムアウト（`CancellationTokenSource.CancelAfter`）を必ず渡すか、`BoundedHttp` 内部で全体に効くタイムアウトを持たせる。

---

## 3.【中】同梱する .NET 8 ランタイムがサポート終了

- .NET 8 は 2026-11-10 にサポート終了済み（今日時点で経過済み）。自己完結版（`--self-contained true`）は .NET 8 ランタイムを同梱するため、以後の .NET 自体の脆弱性修正が届かない。
- 管理者権限で常駐し、生のパケットや外部 JSON を解釈するアプリとしては、ランタイムの無更新は無視できない。
- 対応: .NET 10（現行 LTS）へ更新するのが本筋。当面やむを得ず .NET 8 を使うなら、フレームワーク依存版（`-FrameworkDependent`）にしてOS側の更新に追従する選択もあるが、配布先に .NET ランタイムが要る。

## 4.【低】配置済みアプリが古い中間ビルド

- `C:\Program Files\DbDServerGuard` の実体は 12-28 00:43〜00:54 の中間ビルドで、`runtimeconfig.json` に `EnableUnsafeBinaryFormatterSerialization=true` が残る。現在のソースにはこの設定も `BinaryFormatter` の使用も無いため、最新版を配置し直せば消える。
- 最新の `dist\win-x64` を配置し直すこと（手順は ADR-002 / README 参照）。

---

## 良かった点（確認済み）

- `Program Files\DbDServerGuard`、`%ProgramData%\DbDServerGuard` ともに一般ユーザーからの書き込みが実際に拒否された（ACL 強化は有効）。
- `SafeFileIo` によるリパースポイント拒否・乱数一時ファイル・原子的置換、`ProtectedLocationChecker` の所有者/ACL/リンク検査、`AppInstaller` の公式ファイル名ホワイトリスト、`schtasks.exe` と DLL の System32 固定、`regions.json` のホスト名検証、GeoIP の HTTPS 化と送信前のパブリックIP限定、単一起動 Mutex の `Local\` 化と実プロセス確認は、いずれも意図どおり実装されている。
- 既存の回帰テストは 52 件すべて成功。

## 検証環境
- 実行ユーザー: 非管理者（昇格なし）。配置済みアプリと `dist\win-x64` の自己完結版の双方で #1 を再現。
- ランタイム: .NET 8.0.427 SDK ほか。署名: なし（`NotSigned`）。
- 現時点で自動起動タスクは未登録（`schtasks` で不在）。登録後は #1 がログオン時に自動発火する。

## 出典
- [.NET 8/9 のサポート終了（2026-11-10）— Microsoft DevBlogs](https://devblogs.microsoft.com/dotnet/dotnet-8-9-end-of-support/)
- [.NET リリースとサポート — Microsoft Learn](https://learn.microsoft.com/dotnet/core/releases-and-support)
- [startup hooks の無効化（StartupHookSupport）— runtime config / Microsoft Learn](https://learn.microsoft.com/dotnet/core/runtime-config/)
- [DOTNET_STARTUP_HOOKS を使った永続化・コード実行の解説](https://persistence-info.github.io/Data/dotnetstartuphooks.html)


## 対応状況（2026-12-28 修正）

| 項目 | 深刻度 | 対応 | 検証 |
|---|---|---|---|
| #1 環境変数コード注入 | 重大 | `StartupHookSupport=false`（runtimeconfig の `System.StartupHookProvider.IsSupported:false`）で `DOTNET_STARTUP_HOOKS` をランタイム層で遮断。加えて `EnvironmentGuard` が危険な `DOTNET_*`/`CORECLR_*`/`COR_*`/`COMPLUS_*` を除いたクリーン環境で自己再起動（多層防御）。 | 対照ビルドでフック遮断をライブ確認（false=非実行／true=実行）。回帰テスト2件追加。 |
| #2 BoundedHttp 無限ハング | 高 | `BoundedHttp` に全体タイムアウト（既定20秒、`CancellationTokenSource.CancelAfter`）を追加。全呼び出し元へ自動適用。 | 本文を送らない疑似サーバでタイムアウト発火を回帰テストで確認。 |
| #4 古い中間ビルド | 低 | `EnableUnsafeBinaryFormatterSerialization=false` を明示し dist を再作成。 | 新 runtimeconfig に `false` が出力されることを確認。配置済みの旧ビルドは再配布で置換が必要。 |
| #3 .NET 8 EOL | 中 | **対応済み（2026-12-28）**。全プロジェクトを .NET 10 (LTS) へ移行し、dist も .NET 10 同梱で再作成。 | .NET 10 SDK 10.0.405 をユーザーローカル導入、ビルド成功・回帰テスト55件成功・配布版再作成を確認。 |

### 残る限界（正直な明記）

プロファイラ DLL が昇格した一過性の親プロセスへ `Main` 実行前にアタッチする経路（例: `CORECLR_ENABLE_PROFILING`）は、管理コードからは完全には塞げない。`EnvironmentGuard` は危険な環境変数を除いたクリーン環境で常駐プロセスを再起動することで持続的な汚染を排除するが、再起動前の親プロセスでの実行自体は防げない。根本対策は本修正に加え、クリーンな環境でのプロセス起動（SYSTEM サービス化、または非昇格起動＋必要時のみ昇格）である。
