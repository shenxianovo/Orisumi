---
name: read-orisumi
description: 读 Orisumi 采集的个人数据，回答这个人做了什么、为什么这么做、现在处境如何。用于回顾、总结，或追问某段经历、某个决定。
---

# 读 Orisumi 数据

## 入口

| 要什么 | 用 |
|---|---|
| 全库有哪些设备、来源和日期；指定区间每天的设备活动量及单列的 `accounts` 账号汇总 | `orisumi overview`；`orisumi overview --from T --to T` |
| 一段时间里各设备、各来源先后发生了什么；跨月找同一样东西出现在哪些时刻 | `orisumi events --from T --to T`；加 `--match <URL、ID 或文字>` |
| X 的点赞/转帖者、关注与粉丝、书签/点赞清单和最新互动统计 | `orisumi x <reactions\|followers\|following\|likes\|bookmarks\|metrics\|account>` |
| 一天里各设备的在席、前台、会话与访问，以及 `accounts` 中的云端活动 | `orisumi day --date D` |
| 本人对各家助手说的话，`--replies` 带上回复 | `orisumi said --from T --to T` |
| 一条记录的原始行（含 `said` 去掉的包装和上下文）；它在对话里的前后文 | `orisumi show <ref>`；`orisumi said --around <ref> --replies` |
| 哪段时间有采集、哪里断了 | `orisumi capture coverage --from <时刻> --to <时刻>` |
| 字段含义和每类数据的局限 | 段内 `_readme`、`_kinds`（看 `limitations`）、`_fields` |

`T` 可以是日期，也可以是带时区偏移的时刻，用来精确截断；`capture coverage` 只接受时刻。时段折叠、设备归组和去重交给这些命令，不要自己从表里重算。

## 读法

1. 先立问题。问「为什么」「什么改变了方向」时，理由从本人原话里找，行为数据只当旁证。
2. 每个结论写下什么观测能推翻它，再去另一个来源找。
3. 认定是同一个对象，要靠 ID、URL、视频号这类标识，不靠标题相同或时间相近。
4. 「做完」「停了」「交给别人」不是终点：沿同一对象往后追，到另一个助手或浏览器里找最后一步。每条证据只证明它那一步。
5. 前台时长、访问次数、工作目录，都不等于投入。`idle` 也不等于人不在：有声音在放可能是在看或听，Agent 会话在跑可能是在等，VR 里本来不碰键鼠。前台是远程桌面（如画面共有、OrchardScreen）时，人在操作另一台，两台的活跃时长只算一次。
6. 本人提出的，和助手提议、本人确认的，分开写。助手说做完了，不算做完。
7. 数据里没有的（目的、在别处做的事）留空，不拿前后的记录去补。
8. 助手会话自带解释，会把叙事全拉过去。先问：这天要是没跟助手说话，还能从哪几行讲出来？

`day` 分开读 `devices` 和 `accounts`。带日期的 `overview` 在有账号活动时另列一行 `device=null` 的 `accounts` 汇总。活动的 `device` 为空表示无法确定行为设备，用 `observed_by` 回查各观测主机和原始引用。同一条手机观看被两台电脑补读，也只算一次。

每个判断都附上依据。引用消息或原始行时附 `ref`，读者能用 `orisumi show` 回查。引用 `day` 时写明设备或来源与账号、日期和时段。不要编造 ref。
