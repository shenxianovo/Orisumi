<p align="center">
  <img src="Assets/readme/macos.webp" width="112" alt="Orisumi for macOS">
  &nbsp;
  <img src="Assets/readme/windows.webp" width="112" alt="Orisumi for Windows">
  &nbsp;
  <img src="Assets/readme/android.webp" width="112" alt="Orisumi for Android">
</p>

<h1 align="center">Orisumi</h1>

<p align="center">
  <b>中文</b> · <a href="README_EN.md">English</a> · <a href="README_JP.md">日本語</a>
</p>

<p align="center">
  <strong><em>智能了解全世界，唯独不了解你。</em></strong>
</p>

<p align="center">
  Orisumi 在你自己的电脑和手机上持续记下设备活动、AI 对话和健康数据，让你的 Agent 直接读，也给自己回看。
</p>

<p align="center">
  <a href="https://github.com/shenxianovo/Orisumi/releases"><img src="https://img.shields.io/github/v/release/shenxianovo/Orisumi" alt="最新版本"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-AGPL--3.0--only-blue" alt="许可：AGPL-3.0-only"></a>
</p>

<p align="center">
  <a href="https://orisumi.dev"><b>在线示例</b></a> ·
  <a href="https://docs.orisumi.dev">文档</a> ·
  <a href="#开始使用">开始使用</a> ·
  <a href="CHANGELOG.md">更新日志</a>
</p>

<p align="center">
  <a href="https://orisumi.dev/?view=day&day=2026-12-06"><img src="Assets/readme/day.webp" alt="可视化页面的一天：左边是用量、睡眠和心率，右边每块是五分钟，颜色是当时用的应用"></a></p>

## 为什么做这个

我一直在想一件事：以后的 AI 肯定会越来越聪明，但不管模型卷到什么程度，它都不可能凭空知道你每天怎么过、身体状态怎么样、看过什么、做过哪些决定。个人的基线数据需要冷启动几个月甚至几年的，智能才能据此进行不被 Context 局限的有效分析。而且有些东西今天不记，以后就永远补不回来了。

服务器都能做监控和可观测性，人为什么不行？Orisumi 就是干这个的——把人在数字世界和日常生活里留下的痕迹持续采到本地，攒成一份长期可读的个人事实库，给现在和以后的 AI Agent 读，也给自己回顾。

## 问它一句

```text
你      12 月 6 日我都干了什么？

Agent   $ orisumi day --date 2026-12-06
        $ orisumi said --from 2026-12-06 --to 2026-12-06

        用了 12 小时 23 分钟设备，跟 AI 说了 228 句话，聊得最多的是整理照片。
        打了 13 局 VALORANT，前一晚睡了 7 小时 8 分钟。
```

Agent 用命令行查，仓库自带的 [`read-orisumi`](.agents/skills/read-orisumi/SKILL.md) 技能告诉它每个问题该用哪条命令、怎么核对依据。常用的几条：

| 想知道 | 命令 |
| --- | --- |
| 库里有哪些设备、来源和日期 | `orisumi overview` |
| 某一天各设备在用什么 | `orisumi day --date <日期>` |
| 一段时间里先后发生了什么 | `orisumi events --from <日期> --to <日期>` |
| 跟各家 AI 说过什么 | `orisumi said --from <日期> --to <日期>` |

## 记了什么

目前接的来源都是按我自己的设备和习惯写的：

| 来源 | 内容 | 平台 |
| --- | --- | --- |
| 设备与输入 | 前台应用、窗口、音视频设备和原始键鼠事件；手机上是应用使用和触屏点击 | macOS、Windows、Android |
| 浏览器与内容 | Chrome / Edge 的标签页、访问历史、书签和下载，外加 X 和 B 站 | macOS、Windows |
| AI 对话 | Claude Code、Codex、ChatGPT、Antigravity 的会话记录 | macOS、Windows |
| 游戏 | VRChat、VALORANT 日志 | Windows |
| 健康 | 小米运动健康（国区）的心率、血氧、睡眠、步数等 | macOS |

几台设备可以互相同步，合到一起读。

系统要求：macOS 14 以上（Apple Silicon）、Windows x64（在 Windows 11 上验证）、Android 10 以上（ARM64，触屏点击要借助 [Shizuku](https://shizuku.rikka.app/)）。每个来源具体记哪些字段、有什么限制，见[采集文档](https://docs.orisumi.dev/capture)。

> [!WARNING]
> Orisumi 会采集高度敏感的个人信息（包括生物信息、聊天记录、原始键鼠事件等）。虽然所有数据都只存在本地（或在你自己的设备间同步），用之前还是务必想清楚数据放哪、谁能访问、哪些东西你根本不想留记录。
>
> - 按键记的是键码，连起来能还原你打过的字，可能包括密码。
> - 让 Agent 读的时候，它读到的内容会发给背后的模型服务商。

## 开始使用

**建议直接按自己的场景自己改**。每个人的设备、用的软件、在意的隐私边界和想留的数据差别太大了，仓库里这些采集器是按我自己的生活习惯凑出来的，大概率不适合原样照搬。把它当成一个底座或者参考，挑你要的改就行。

最省事的办法是克隆下来，交给你的 Agent：

```text
读 AGENTS.md 和 Docs/content/docs，在这台电脑上装一份 Orisumi 开发实例。
先问我用哪些设备和软件、哪些东西不想留记录，再照着改采集器。
```

自己动手的话，macOS 上需要 .NET 11 SDK、完整的 Xcode、Node.js 24.14 以上，和一张[自签名的代码签名证书](https://docs.orisumi.dev/development/release#签名与权限)：

```sh
git clone https://github.com/shenxianovo/Orisumi.git
cd Orisumi
dotnet run --project Tools/Dev -- dev setup
orisumi-dev deploy
orisumi-dev capture status
```

装好后窗口会带着你打开辅助功能权限、装上浏览器扩展，各一次。命令见[开发入口](https://docs.orisumi.dev/development)。Windows 的工具链见 [Windows 客户端](https://docs.orisumi.dev/development/windows)，手机应用见 [Android](https://docs.orisumi.dev/development#android)。

想原样用我这份，可以从 [Releases](https://github.com/shenxianovo/Orisumi/releases) 下载，步骤见[首次安装](https://docs.orisumi.dev/development/release#首次安装)。

## 自己回看

除了命令行，还有一个看每天和翻原始数据的本地 3D 可视化页面，怎么启动见[可视化页面](https://docs.orisumi.dev/query/viz)。不装也能在[在线示例](https://orisumi.dev)里先逛逛。

| 一个月 | 一年 |
| --- | --- |
| ![三十天，每天一行，颜色是当时用的应用](Assets/readme/month.webp) | ![一年的使用时段堆成一片地形，越高用得越多](Assets/readme/year.webp) |

## 走到现在

这个项目从 2026 年 2 月启动、我自己也一直跑着这套东西，中间推倒重写过好几版。早先也折腾过「用一套通用语义模型描述一切」，后来发现维护成本太高，干脆放弃预先建模，改成只忠实记原始观测和上下文，按来源写进本地分段 SQLite（每个库自带表和字段说明，以后软件换了也还能读懂），再给 Agent 和本地可视化页面提供读取能力。只要事实都在，越来越强的智能一定能从里面看出些东西(就算大睡也得留点东西吧喂!

## 文档

- [概览](https://docs.orisumi.dev/overview)：架构、存储、多设备同步
- [采集](https://docs.orisumi.dev/capture)：采集原则、各来源记了什么、怎么新增采集器
- [查询](https://docs.orisumi.dev/query)：命令怎么读、整理规则、可视化页面
- [开发](https://docs.orisumi.dev/development)：安装、命令一览、检查、发布与更新

## 许可

代码用 [AGPL-3.0-only](LICENSE)，文档正文和原创图解用 [CC BY-NC-SA 4.0](LICENSE-DOCS)，具体范围看[许可说明](https://docs.orisumi.dev/overview#许可)。
