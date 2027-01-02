<p align="center">
  <img src="Assets/readme/macos.webp" width="112" alt="Orisumi for macOS">
  &nbsp;
  <img src="Assets/readme/windows.webp" width="112" alt="Orisumi for Windows">
  &nbsp;
  <img src="Assets/readme/android.webp" width="112" alt="Orisumi for Android">
</p>

<h1 align="center">Orisumi</h1>

<p align="center">
  <a href="README.md">中文</a> · <b>English</b> · <a href="README_JP.md">日本語</a>
</p>

<p align="center">
  <strong><em>AI knows the whole world. Everything but you.</em></strong>
</p>

<p align="center">
  Orisumi keeps a record of your device activity, AI chats and health data on your own computers and phone, for your agent to read and for you to look back on.
</p>

<p align="center">
  <a href="https://github.com/shenxianovo/Orisumi/releases"><img src="https://img.shields.io/github/v/release/shenxianovo/Orisumi" alt="Latest release"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-AGPL--3.0--only-blue" alt="License: AGPL-3.0-only"></a>
</p>

<p align="center">
  <a href="https://orisumi.dev"><b>Live demo</b></a> ·
  <a href="https://docs.orisumi.dev">Docs</a> ·
  <a href="#getting-started">Getting started</a> ·
  <a href="CHANGELOG.md">Changelog</a>
  <br>
  <sub>The demo, docs and changelog are in Chinese for now.</sub>
</p>

<p align="center">
  <a href="https://orisumi.dev/?view=day&day=2026-12-06"><img src="Assets/readme/day.webp" alt="One day in the visualization page: usage, sleep and heart rate on the left; on the right, each block is five minutes, colored by the app in use"></a>
</p>

## Why I'm building this

There's something I keep coming back to: AI is only going to get smarter, but however far the model race goes, it can't know out of thin air how you spend your days, how your body is doing, what you've seen, or what decisions you've made. Your personal baseline needs months or even years of cold start before an AI can use it for real analysis that isn't boxed in by its context. And some things, if you don't record them today, are gone for good.

Servers get monitoring and observability, so why not people? That's what Orisumi does. It keeps collecting the traces you leave in the digital world and in daily life, stores them locally, and builds them into a personal store of facts that stays readable for years: for the AI agents of today and tomorrow, and for looking back yourself.

## Ask it something

```text
You     What did I do on December 6?

Agent   $ orisumi day --date 2026-12-06
        $ orisumi said --from 2026-12-06 --to 2026-12-06

        You used your devices for 12 hours 23 minutes and said 228 things to AI,
        mostly about sorting photos. You played 13 matches of VALORANT, and
        slept 7 hours 8 minutes the night before.
```

Agents query it from the command line. The bundled [`read-orisumi`](.agents/skills/read-orisumi/SKILL.md) skill (in Chinese) tells them which command answers which question and how to check the evidence. The common ones:

| To find out | Run |
| --- | --- |
| Which devices, sources and dates are in the store | `orisumi overview` |
| What each device was used for on a given day | `orisumi day --date <date>` |
| What happened over a period, in order | `orisumi events --from <date> --to <date>` |
| What you said to each AI | `orisumi said --from <date> --to <date>` |

## What it records

The sources so far were all written around my own devices and habits:

| Source | What | Platforms |
| --- | --- | --- |
| Devices and input | Foreground apps, windows, audio and video devices, and raw keyboard and mouse events; on the phone, app usage and screen touches | macOS, Windows, Android |
| Browser and content | Tabs, history, bookmarks and downloads in Chrome / Edge, plus X and Bilibili | macOS, Windows |
| AI chats | Conversations in Claude Code, Codex, ChatGPT and Antigravity | macOS, Windows |
| Games | VRChat and VALORANT logs | Windows |
| Health | Heart rate, blood oxygen, sleep, steps and more from Mi Fitness (mainland China region) | macOS |

Your devices can sync with each other, so everything reads as one.

Requirements: macOS 14 or later (Apple Silicon), Windows x64 (tested on Windows 11), Android 10 or later (ARM64; recording touches needs [Shizuku](https://shizuku.rikka.app/)). For the exact fields and limits of each source, see the [capture docs](https://docs.orisumi.dev/capture).

> [!WARNING]
> Orisumi collects highly sensitive personal information, including biometric data, chat logs and raw keyboard and mouse events. All of it stays local (or syncs between your own devices), but before you use it, do think through where the data lives, who can access it, and what you'd rather not have on record at all.
>
> - Key presses are stored as key codes. Put together, they can reveal what you typed, possibly including passwords.
> - When an agent reads your data, what it reads is sent to the model provider behind it.

## Getting started

**I'd suggest changing it to fit your own life.** People differ too much in their devices, their software, where they draw the line on privacy, and what they want to keep. The collectors here were pieced together around my own habits, and most likely won't suit you as they are. Treat this as a base or a reference: take the parts you want and change them.

The easiest way is to clone it and hand it to your agent:

```text
Read AGENTS.md and Docs/content/docs (they are in Chinese), and set up
an Orisumi development instance on this computer. First ask me which devices
and apps I use and what I don't want recorded, then adapt the collectors.
```

To do it by hand on macOS, you need the .NET 11 SDK, the full Xcode, Node.js 24.14 or later, and a [self-signed code signing certificate](https://docs.orisumi.dev/development/release#签名与权限):

```sh
git clone https://github.com/shenxianovo/Orisumi.git
cd Orisumi
dotnet run --project Tools/Dev -- dev setup
orisumi-dev deploy
orisumi-dev capture status
```

After that, the window walks you through the Accessibility permission and the browser extension, once each. The commands are in the [development guide](https://docs.orisumi.dev/development). For the Windows toolchain see [Windows client](https://docs.orisumi.dev/development/windows), and for the phone app see [Android](https://docs.orisumi.dev/development#android).

If you want to use my version as it is, download it from [Releases](https://github.com/shenxianovo/Orisumi/releases) and follow [first install](https://docs.orisumi.dev/development/release#首次安装).

## Looking back

Besides the command line, there is a local 3D visualization page for going through your days and browsing the raw data. See [visualization page](https://docs.orisumi.dev/query/viz) for how to start it. You can also wander around the [live demo](https://orisumi.dev) without installing anything.

| A month | A year |
| --- | --- |
| ![Thirty days, one row per day, colored by the app in use](Assets/readme/month.webp) | ![A year of usage piled into a landscape: the higher, the more use](Assets/readme/year.webp) |

## How it got here

The project started in February 2026. I've been running it myself all along, and I've torn it down and rewritten it several times. Early on I tried to describe everything with one universal semantic model, then found it cost far too much to maintain, so I gave up modeling things in advance. Now it just records raw observations and their context faithfully, writes them per source into local segmented SQLite files (each one carries descriptions of its own tables and fields, so it can still be understood after the software changes), and gives agents and the local visualization page a way to read them. As long as the facts are there, ever stronger AI is bound to see something in them. (Even if I go for the big sleep, I've gotta leave something behind, come on!)

## Docs

The docs are in Chinese for now.

- [Overview](https://docs.orisumi.dev/overview): architecture, storage, syncing devices
- [Capture](https://docs.orisumi.dev/capture): principles, what each source records, how to add a collector
- [Query](https://docs.orisumi.dev/query): how the commands read the data, cleanup rules, the visualization page
- [Development](https://docs.orisumi.dev/development): setup, commands, checks, releases and updates

## License

Code is under [AGPL-3.0-only](LICENSE). Documentation text and original diagrams are under [CC BY-NC-SA 4.0](LICENSE-DOCS). See the [license notes](https://docs.orisumi.dev/overview#许可) (in Chinese) for the exact scope.
