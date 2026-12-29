<p align="right"><a href="README.en.md">English</a> ・ <a href="README.ko.md">한국어</a></p>

# DbDServerGuard

Dead by Daylight で、東京など好きなサーバーにつながりやすくする Windows 用ツールです。ロビーで実際の接続先と Ping も確認できます。

<p align="center">
  <a href="https://github.com/kappa32o/DbDServerGuard/releases/latest/download/DbDServerGuard-win-x64.zip"><img src="docs/images/download-windows.svg" alt="Windows 版をダウンロード" width="400"></a><br>
  <sub>Windows 10 / 11（64bit）・無料・約 100 MB</sub>
</p>

> [!IMPORTANT]
> **非公式ツールです。自己責任で使ってください。**
> Behaviour Interactive とは無関係で、承認もサポートも受けていません。`hosts` で地域を選ぶことについて、公式が許可または禁止しているという記述は見つかっていません。[利用規約](https://deadbydaylight.com/eula)を読んだうえで、使うかどうかを判断してください。

## できること

- ワンクリックで「東京のみ」「東京＋ソウル（過疎時）」「すべて解除」を切り替え。一覧から好きな地域を組み合わせることもできます
- ロビーにいる間、接続先の地域と推定 Ping をゲーム画面の隅に表示
- 選んでいない地域につながったときや Ping が高いときは、試合が始まる前に警告
- DbD を起動すると、どのモードで遊ぶかを選ぶ画面を表示（初期設定で ON）
- DbD を終了すると、`hosts` を自動で元に戻す（初期設定で ON）
- 4 分以上の試合をマッチ履歴に自動で記録（保存先は自分の PC だけ）
- Dead by Queue から取得した、各地域の稼働状況とキラー／サバイバーの待ち時間を表示

## 仕組み

DbD はマッチングの前に、各地域のサーバーまでの Ping を測ります。このツールは Windows の `hosts` ファイルを書き換え、選んだ地域だけを測れるようにします。

ゲームのファイルは変更せず、試合の通信も遮断しません。ほかの地域にはつながりにくくなりますが、必ず選んだ地域につながるとは限りません。

## 使い方

1. [zip をダウンロード](https://github.com/kappa32o/DbDServerGuard/releases/latest/download/DbDServerGuard-win-x64.zip)し、右クリックして「すべて展開」を選びます。展開したフォルダの `DbDServerGuard.exe` を起動してください。コード署名がないため、Windows の警告が出ることがあります。
2. 案内画面で「セットアップして開始」を押し、Windows の確認画面（UAC）で「はい」を選びます。管理者の許可が必要なのは、セットアップ、更新、削除のときだけです。
3. DbD を起動し、表示された画面で接続モードを選びます。

> [!WARNING]
> **アプリの終了、サービスの停止、PC の再起動だけでは、`hosts` は元に戻りません。** 戻すときは「すべて解除」を押してください。
> DbD 終了時の自動解除は、このアプリが起動している間だけ有効です。

### アンインストール

1. 「サーバー」タブで「すべて解除」を押します。
2. 「設定・診断」タブで「バックグラウンド機能を削除」を押します。

### 言語と優先サーバーの変更

どちらも「設定・診断」タブで変更できます。優先サーバーの初期設定は、日本語なら東京、韓国語ならソウルです。英語の場合は、初回に各地域の Ping を測って近いサーバーを提案します。

## 動作環境

| 項目 | 要件 |
|---|---|
| OS | Windows 10（64bit、バージョン 1607 以降）または Windows 11（64bit）。ARM64 版と S モードは非対応 |
| DbD | PC 版（Steam、Epic Games Store、Microsoft Store / Xbox アプリ）。家庭用ゲーム機は非対応 |
| 追加ソフト | 不要（.NET 10 ランタイム同梱） |
| 空き容量 | 約 300 MB 以上 |
| ネットワーク | IPv4 のインターネット接続 |
| 画面設定 | ロビーの表示を使う場合は、DbD を「ボーダーレスウィンドウ」か「ウィンドウ」にする |

- セキュリティソフトが `hosts` を保護している場合は、例外設定が必要になることがあります。
- 表示される地域と Ping は推定値です。VPN や ExitLag などと併用すると、実際と異なることがあります。

## 外部との通信

| 通信先 | 目的 |
|---|---|
| `ip-ranges.amazonaws.com` | 地域の判定に使う AWS の IP リストの取得 |
| `freeipapi.com`、`ipwho.is`、`get.geojs.io` | AWS のリストで地域が分からないときの確認（**接続先サーバーの IP アドレスを送信**） |
| `api.deadbyqueue.com` | 稼働状況と待ち時間の取得 |
| `github.com` | 新しいバージョンの確認（起動時と 24 時間ごと。設定で OFF にできます）とダウンロード |
| `1.1.1.1`、`8.8.8.8`（UDP 53）、AWS GameLift（UDP 7770） | Ping の計測 |

アプリの「要望を送る」を押すと、ブラウザーで受付ページが開きます。アプリから渡すのはバージョン情報だけです。

## 要望・不具合の連絡

アプリのタブの右にある「要望を送る」から送れます。GitHub のアカウントがあれば、[Issues](https://github.com/kappa32o/DbDServerGuard/issues/new?template=request.yml) にも書けます。Issues は誰でも見られるので、IP アドレスや個人情報は書かないでください。

届いた要望は、名前や連絡先を除いて要約し、[要望の一覧](https://github.com/kappa32o/DbDServerGuard/issues?q=is%3Aissue%20sort%3Areactions-%2B1-desc)で公開します。対応状況は「受付」「検討中」「対応中」「対応済み」「見送り」のラベルで確認できます。

同じ要望があれば、最初の投稿に 👍 を付けてください（GitHub のアカウントが必要）。一覧は 👍 の多い順に並びます。対応した要望は[変更履歴](CHANGELOG.md)に載せます。

## データの保存先

- `%LOCALAPPDATA%\DbDServerGuard`: 設定、マッチ履歴、地域判定のキャッシュ
- `%ProgramData%\DbDServerGuard`: `hosts` のバックアップ（書き換え前の状態。最大 20 件）、AWS の IP リスト

コードの変更（プルリクエスト）は受け付けていません。詳しくは[ご意見・ご要望](CONTRIBUTING.md)を見てください。セキュリティの問題を見つけたときは、公開の場に書かず、[この方法](SECURITY.md)で報告してください。

## 開発者向け

ビルド方法、配布用ファイルの作り方、設計資料は[開発者向けの情報](docs/development.md)を見てください。

## 利用条件

アプリは無料で使えます。ソースコードの著作権は kappa32o にあり、改変と再配布は許可していません（GitHub の利用規約で認められている範囲を除く）。
