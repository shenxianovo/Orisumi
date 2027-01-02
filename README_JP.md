<p align="center">
  <img src="Assets/readme/macos.webp" width="112" alt="Orisumi for macOS">
  &nbsp;
  <img src="Assets/readme/windows.webp" width="112" alt="Orisumi for Windows">
  &nbsp;
  <img src="Assets/readme/android.webp" width="112" alt="Orisumi for Android">
</p>

<h1 align="center">Orisumi</h1>

<p align="center">
  <a href="README.md">中文</a> · <a href="README_EN.md">English</a> · <b>日本語</b>
</p>

<p align="center">
  <strong><em>AIは、世界を知っている。あなたのことだけ、知らない。</em></strong>
</p>

<p align="center">
  Orisumi は、デバイスの活動、AI との会話、健康データを自分の PC とスマホに記録し続けます。AI エージェントにそのまま読ませることも、自分で振り返ることもできます。
</p>

<p align="center">
  <a href="https://github.com/shenxianovo/Orisumi/releases"><img src="https://img.shields.io/github/v/release/shenxianovo/Orisumi" alt="最新リリース"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-AGPL--3.0--only-blue" alt="ライセンス：AGPL-3.0-only"></a>
</p>

<p align="center">
  <a href="https://orisumi.dev"><b>デモ</b></a> ·
  <a href="https://docs.orisumi.dev">ドキュメント</a> ·
  <a href="#はじめかた">はじめかた</a> ·
  <a href="CHANGELOG.md">変更履歴</a>
  <br>
  <sub>デモ、ドキュメント、変更履歴は今のところ中国語のみです。</sub>
</p>

<p align="center">
  <a href="https://orisumi.dev/?view=day&day=2026-12-06"><img src="Assets/readme/day.webp" alt="可視化ページの一日。左に使用時間、睡眠、心拍、右はひとつのブロックが 5 分で、色はそのとき使っていたアプリ"></a>
</p>

## なぜ作っているのか

ずっと考えていることがあります。これからの AI は、間違いなくどんどん賢くなります。でも、モデルの競争がどこまで進んでも、あなたが毎日どう過ごし、体調がどうで、何を見て、どんな決断をしてきたかを、何もないところから知ることはできません。個人のベースラインになるデータは、数か月、ときには数年のコールドスタートを経てはじめて、コンテキストに縛られない分析に使えるようになります。それに、今日記録しておかないと、二度と取り戻せないものもあります。

サーバーには監視もオブザーバビリティもあるのに、人間にはどうしてないのでしょう？ Orisumi がやっているのは、まさにそれです。デジタルの世界と日々の暮らしに残る痕跡をローカルに集め続け、長く読める個人の事実データベースに育てていきます。読むのは、今とこれからの AI エージェント、そして振り返る自分自身です。

## 聞いてみる

```text
あなた    12月6日、何してた？

Agent     $ orisumi day --date 2026-12-06
          $ orisumi said --from 2026-12-06 --to 2026-12-06

          デバイスを使ったのは12時間23分。AIには228回話しかけていて、
          いちばん多かった話題は写真の整理です。
          VALORANTを13試合プレイし、前の晩は7時間8分眠りました。
```

エージェントはコマンドラインで調べます。どの質問にどのコマンドを使い、根拠をどう確かめるかは、同梱のスキル [`read-orisumi`](.agents/skills/read-orisumi/SKILL.md)（中国語）が教えます。よく使うもの：

| 知りたいこと | コマンド |
| --- | --- |
| どのデバイス、ソース、日付の記録があるか | `orisumi overview` |
| ある日、各デバイスで何を使っていたか | `orisumi day --date <日付>` |
| ある期間に何がどの順で起きたか | `orisumi events --from <日付> --to <日付>` |
| それぞれの AI に何を話したか | `orisumi said --from <日付> --to <日付>` |

## 記録するもの

今あるソースは、どれも私自身のデバイスと習慣に合わせて書いたものです。

| ソース | 内容 | プラットフォーム |
| --- | --- | --- |
| デバイスと入力 | 前面のアプリ、ウィンドウ、音声・映像デバイス、キーボードとマウスの生イベント。スマホではアプリの使用と画面タッチ | macOS、Windows、Android |
| ブラウザとコンテンツ | Chrome / Edge のタブ、閲覧履歴、ブックマーク、ダウンロード。加えて X と bilibili | macOS、Windows |
| AI との会話 | Claude Code、Codex、ChatGPT、Antigravity の会話記録 | macOS、Windows |
| ゲーム | VRChat と VALORANT のログ | Windows |
| 健康 | Mi Fitness（中国本土リージョン）の心拍、血中酸素、睡眠、歩数など | macOS |

デバイス同士で同期して、まとめて読むこともできます。

動作環境：macOS 14 以降（Apple Silicon）、Windows x64（Windows 11 で確認）、Android 10 以降（ARM64。画面タッチの記録には [Shizuku](https://shizuku.rikka.app/) が必要）。ソースごとの項目と制限は[収集のドキュメント](https://docs.orisumi.dev/capture)を見てください。

> [!WARNING]
> Orisumi は、生体情報、チャットの記録、キーボードとマウスの生イベントなど、非常にセンシティブな個人情報を集めます。データはすべてローカルに置かれます（または自分のデバイス間で同期されます）が、それでも使う前に、データをどこに置くか、誰がアクセスできるか、そもそも記録を残したくないものは何かを、必ずよく考えてください。
>
> - キー入力はキーコードで記録します。つなげると、打った文字を復元できます。パスワードが含まれる可能性もあります。
> - エージェントに読ませると、読んだ内容はその背後のモデル提供元に送信されます。

## はじめかた

**自分の使い方に合わせて、自分で作り変えるのがおすすめです。** 使うデバイスもソフトも、気になるプライバシーの線引きも、残したいデータも、人によって違いすぎます。ここにあるコレクターは私の生活習慣に合わせて組んだもので、そのままではたぶん合いません。土台か参考だと思って、欲しいところだけ取って変えてください。

いちばん手軽なのは、クローンして自分のエージェントに任せることです。

```text
AGENTS.md と Docs/content/docs（中国語）を読んで、
このPCに Orisumi の開発インスタンスを入れて。
先に、使っているデバイスとソフト、記録を残したくないものを私に聞いて、
それに合わせてコレクターを直して。
```

macOS で自分で入れる場合は、.NET 11 SDK、完全版の Xcode、Node.js 24.14 以降と、[自己署名のコード署名証明書](https://docs.orisumi.dev/development/release#签名与权限)が必要です。

```sh
git clone https://github.com/shenxianovo/Orisumi.git
cd Orisumi
dotnet run --project Tools/Dev -- dev setup
orisumi-dev deploy
orisumi-dev capture status
```

入れたあと、ウィンドウの案内に沿って、アクセシビリティの許可とブラウザ拡張機能の追加を一度ずつ行います。コマンドは[開発ガイド](https://docs.orisumi.dev/development)にあります。Windows のツールチェーンは [Windows クライアント](https://docs.orisumi.dev/development/windows)、スマホアプリは [Android](https://docs.orisumi.dev/development#android) を見てください。

私の版をそのまま使いたい場合は、[Releases](https://github.com/shenxianovo/Orisumi/releases) からダウンロードして、[初回インストール](https://docs.orisumi.dev/development/release#首次安装)の手順に従ってください。

## 自分で振り返る

コマンドラインのほかに、毎日を眺めたり生データをめくったりできる、ローカルの 3D 可視化ページがあります。起動方法は[可視化ページ](https://docs.orisumi.dev/query/viz)へ。インストールしなくても、[デモ](https://orisumi.dev)を見て回れます。

| 一か月 | 一年 |
| --- | --- |
| ![30 日分。一日が一行で、色はそのとき使っていたアプリ](Assets/readme/month.webp) | ![一年の使用時間を積み上げた地形。高いほどよく使っている](Assets/readme/year.webp) |

## ここまでの道のり

このプロジェクトは 2026 年 2 月に始まり、私自身もずっと動かし続けています。途中で何度も、ゼロから書き直しました。初めのころは「ひとつの汎用セマンティックモデルですべてを記述する」ことも試しましたが、維持コストが高すぎるとわかり、事前にモデル化するのはきっぱりやめました。今は生の観測とその文脈だけを忠実に記録し、ソースごとにローカルの分割 SQLite へ書き込んで（どのデータベースにもテーブルと項目の説明が入っているので、将来ソフトが変わっても読み解けます）、エージェントとローカルの可視化ページから読めるようにしています。事実さえ残っていれば、どんどん強くなる知能が、きっとそこから何かを見つけてくれるはずです（たとえ永い眠りについても、何かは残しておかないとでしょ！）

## ドキュメント

今のところ中国語のみです。

- [概要](https://docs.orisumi.dev/overview)：アーキテクチャ、ストレージ、デバイス間の同期
- [収集](https://docs.orisumi.dev/capture)：収集の原則、各ソースが記録するもの、コレクターの追加方法
- [クエリ](https://docs.orisumi.dev/query)：コマンドの読み方、整理ルール、可視化ページ
- [開発](https://docs.orisumi.dev/development)：インストール、コマンド一覧、チェック、リリースと更新

## ライセンス

コードは [AGPL-3.0-only](LICENSE)、ドキュメントの本文とオリジナルの図は [CC BY-NC-SA 4.0](LICENSE-DOCS) です。詳しい範囲は[ライセンスの説明](https://docs.orisumi.dev/overview#许可)（中国語）を見てください。
