# ADR-007: アプリからの更新

- 日付: 2026-12-29
- 状態: 提案（署名の鍵を作るまで、機能は無効）
- 関連: [ADR-004 権限分離](ADR-004-privilege-separation.md)

## 決定

1. **自動で行うのは確認だけ**。画面が起動時と 24 時間ごとに GitHub Releases の `update.json` を見る。ダウンロードと入れ替えは、利用者が「今すぐ更新」を押したときだけ行う。`LocalSystem` のサービスは更新に関わらない。
2. **更新情報に電子署名を付ける**。`update.json` は版番号、zip の SHA-256、サイズに ECDSA P-256 で署名したもの。公開鍵は `src/DbDServerGuard.Core/Updates/update-public-keys.txt` に置き、アプリへ埋め込む。秘密鍵は GitHub に置かない。GitHub のアカウントを乗っ取られても、秘密鍵がなければ更新として配れない。
3. **検証は管理者権限の側で行う**。ダウンロード先は一般ユーザーが書き換えられる。そのため UAC で昇格させるのは、必ず Program Files に配置済みの `DbDServerGuard.Service.exe --install-update` にする。この EXE が zip を `%ProgramData%\DbDServerGuard\update-staging`（管理者だけが書ける）へ写し、写したほうを検証してから展開する。
4. **入れ替えは、展開した新しい版の `--install` が行う**。手順が版によって変わっても、新しい版の手順で導入できる。
5. **起動中の EXE は名前を変えて退避する**。画面を閉じずに入れ替え、失敗を画面に出せる。新しいサービスが起動しなければ、前の版のファイルへ戻す。
6. **今の版より新しい版だけを受け入れる**。古い版の正しい署名を使って、脆弱性のある版へ戻されるのを防ぐ。

## 流れ

| 順 | 実行する側 | すること |
|---|---|---|
| 1 | 画面（通常権限） | `releases/latest/download/update.json` を取得し、署名と版番号を確かめて案内を出す |
| 2 | 画面 | 利用者が押したら zip を `%LOCALAPPDATA%\DbDServerGuard\updates` に保存し、サイズと SHA-256 を確かめる |
| 3 | 配置済みのサービス EXE（管理者） | 保護された場所へ写し、署名、版番号、サイズ、SHA-256、ファイル名を確かめて展開する |
| 4 | 新しいサービス EXE（管理者） | 既存のセットアップ処理でファイルを入れ替え、サービスを起動する |
| 5 | 画面 | Program Files の新しい画面を起動して終了する。hosts の設定は変えない |

DbD の起動中は更新しない。編集した `regions.json` は標準の内容に戻るため、先に確認を出す。

以下のコマンドは .NET 10 SDK を使う。SDK を標準でない場所に入れている場合は、先に `$env:PATH = "<SDK のフォルダ>;$env:PATH"` を実行する。

## 最初に 1 回だけ: 鍵を作る

```powershell
dotnet run --project tools\UpdateSigner -c Release -- new-key "$HOME\Documents\dsg-update-key.pem" src\DbDServerGuard.Core\Updates\update-public-keys.txt
```

- 公開鍵が追記された `update-public-keys.txt` だけをコミットする。
- 秘密鍵の `.pem` とパスワードは、別の場所にも控えを取る。なくすと、配布済みのアプリへ更新を配れなくなり、利用者に手で入れ直してもらうことになる。
- 鍵を替えるときは、新しい公開鍵を足した版を古い鍵で署名して配り、その次の版から新しい鍵を使う。

## リリースの手順

1. 版番号を上げる: `IpcMessages.cs` の `ServiceVersion`、サービスの csproj の `Version` と `FileVersion`、画面の csproj の `Version`。食い違うとテストが失敗する。`CHANGELOG.md` の「次の版」も版番号と日付に変える。
2. main に反映し、CI の成功を確かめる。
3. `.\scripts\release.ps1 -KeyPath "$HOME\Documents\dsg-update-key.pem"` を実行する。`dist\release` に zip と `update.json` ができる。
4. GitHub で `v版番号`（例 `v1.2.0`）のリリースを作り、2 つのファイルを名前を変えずに載せて公開する。説明には `CHANGELOG.md` と同じ内容を書く。アプリの「変更内容」ボタンがこのページを開く。

公開中の zip だけ、または `update.json` だけを差し替えない。組が合わないと、利用者の更新は検証で止まる。

## 制約

- 更新機能のない版（1.1.0 の svc6 まで）からは、最初の 1 回だけ手で入れ替える。
- リポジトリが非公開の間は、利用者のアプリから更新を取得できない。
- この署名は Windows のコード署名ではない。最初にダウンロードした zip が本物かどうかは、これでは確かめられない。Windows の警告も消えない。
- 秘密鍵が漏れると、偽の更新を配られうる。
