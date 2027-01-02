# Changelog

## [Unreleased]

- 首次安装有引导：Mac 和 Windows 装好后窗口自己打开，一次只说一件事，做完一步自动到下一步。Mac 的「辅助功能」和 Chrome 扩展都配一张跟着系统窗口的小卡片，应用图标和扩展文件夹按住就能拖过去。
- Windows 第一次点「开始记录」时弹出系统授权，不再要求去管理员终端运行命令。
- 扩展从别的文件夹加载、接不上时，窗口会说明原因。
- Android 首次打开时依次带着打开使用情况权限、后台不受限、小米自启动、定位和通知使用权。后四项可以跳过，之后在当天列表底部继续设置。没装 Shizuku 时不再一直提示「点击没有在记录」。
- Android 新增定位（`location`，被动接收加后台唤醒低频主动取点）、当前 Wi-Fi（`wifi`）、通知元数据（`notification`，不含标题和正文）、媒体播放会话（`media_session`）采集，以及 Android 15 使用日志中的媒体播放起止（`MEDIA_START`/`MEDIA_STOP`）；各通道按各自授权独立运行、共用全局暂停。
- 界面文案重新过了一遍：「采集」「通道」这类内部说法换成日常用语，统一叫「记录」。Windows 的麦克风和摄像头使用记录不再写成「权限」。
- `orisumi capture today` 增加 `extension`（扩展目录和是否被拒绝）和各来源的 `seen`（在本机是否运行过）。

## [8.0.0] - 2026-12-31

**8.0 不提供 7.x 迁移。** 全新安装见[发布与更新](https://github.com/shenxianovo/Orisumi/blob/v8.0.0/Docs/content/docs/development/release.mdx#首次安装)。

- 桌面采集器合入 `orisumi`，每个来源仍独立运行，统一用 `orisumi <来源> capture`。macOS 和 Windows 默认开启全部观测通道。部署、安装和 NativeAOT 验证改为整包操作，`describe` 只报告宿主名和整包构建标识。
- 浏览器扩展在连接时上报实际浏览器产品名（`chrome` 或 `edge`），不再将 Edge 记录为 `chrome`；`download`、`bookmark`、`page` 的对象键前缀改为 `<browser>/<profile_id>/…`。
- X 列表与帖子按同一次响应入库，用户档案逐字段按请求顺序更新。X 补读会自动打开只有文章标题、缺少正文的帖子，每轮最多 4 篇。已有正文的文章会跳过。
- X 从已加载的帖子识别回复、引用和提及，记录本人帖子的点赞者、转帖者、互动统计和双向关注关系。关注、点赞和书签按请求开始时间 `requested_at` 合并，避免跨设备晚到的旧响应覆盖较新状态；采集只看本流，陌生对象的普通否定标记不入库。本人帖子统计随段结转作者 ID，只同步新段也能查到对应账号。快照区分首次读取和最后确认，跨设备可识别重新点赞、重新关注和统计回落。补读没接上时保留旧位置，扩展详情页可从头翻到底。`orisumi x` 可查最近已知关系和最新统计：`likes`、`bookmarks`、`metrics` 用 `author` 标出帖子作者（前两项用 `--author` 筛选），`reactions`、`followers`、`following`、`account` 用 `user`，`kind` 统一为单数（如 `like`、`bookmark`、`follower`）。
- B站一键三连按实际成功项记录，`action.operation` 保留原始操作标识。关注改用 `follow.present`，列表的请求开始时间改用 `requested_at`。
- 浏览器查询用 `browser.collector_tab` 和 `browser.tab` 的网址停留区间过滤 X 和 B站的补读访问。只同步浏览器流也能过滤。移除跨流双写，`x.sync` 和 `bilibili.sync` 改用 `profile` 身份范围，只记补读 ID、触发方式、起止时间与结果，去掉 `browser_session`、`tab_id` 和 `urls_json`。
- ChatGPT 消息、运动健康和站点活动跨设备合并。云端活动用 `observed_by` 列出来源，无法确定行为设备时 `device` 为空。`day` 和按天的 `overview` 用 `accounts` 单列这些活动。
- `raw state` 把抽样状态显示为观测点和最后已知值，`show` 可查逐字段确认时间。缺段后连续区间不再向前延伸到缺失的历史。
- Mac 和 Windows 窗口重画，两边同一个样子：一天里每个来源是一行色块，断开处留空或打斜线，点开看各个通道。左侧是在采集的来源数、今天记录的时长、中断和读取失败。
- Windows 窗口不再用 WinUI，宿主目录从约 95 MB 缩到约 31 MB，窗口打开更快，占用内存更少。窗口暂时不支持读屏软件。
- Android 界面重画：每小时一行色块，标出用着的应用和没采到的时段，上方是使用时长、切换次数和点击数。不再列逐条事件。最近一次同步的结果会留住。Shizuku 没运行时，读取和暂停不再每次多等 3 秒。安装包再缩小约 5 MB。
- Android 确认暂停时如果正好在读取，之后按下的点击也不再入库。
- Mac、Windows 和 Android 应用支持中文、日文和英文，跟随系统语言。某个通道读不到时，菜单栏和托盘也显示有问题。
- 新增 `orisumi capture today`，用 JSON 输出本机今天的采集情况：各来源的运行时段、通道空档、中断和最近的问题。
- 桌面包改用 Zstd 压缩。安装时保留 macOS 启动入口的硬链接，macOS 发布包移除调试符号。
- Android 按屏幕密度生成启动图标，APK 缩小约 1.4 MB。
- Codex 采集器从 ChatGPT 桌面端本地缓存读取云会话，单独保存已见的消息和分支。`orisumi said --source chatgpt --replies` 可查看当前分支的提问和回复。缓存可能只覆盖部分会话或页面。
- `orisumi said` 按消息中的原始顺序显示 Claude、Codex 和 ChatGPT 的文字、图片和文档占位符；Claude 混合块中的多个工具调用与工具结果分别记录。
- 分段契约升至 5，同步协议升至 v5。热段只更新观测确认时间也会同步。同步静默跳过落后的副本。同一修订的热段若事实序号和写入版本号一进一退，仍会拒收。传输记录增加进度对应的写入版本号。同步会话和传输记录改用结构化拒收与错误码（`error_code`、`error_source`、`reason_code`），统一 CLI、同步库和 Android 的拒收结果，无本地标识的副本握手允许设备键为空。未订阅的普通来源在拉取和推送两个方向均静默跳过，仅明确标记 `require_subscription` 的必需来源（如 Android 本机采集）未订阅时才拒收 `source_not_subscribed`。缺少设备标识时，仅凭本机当前指针识别无标识流。跨段结转与最新状态折叠要求观测方式、身份范围、字段 SQL 类型、单位和联动字段组一致。查询拒绝未迁移的分段。`capture coverage` 运行证据的 `scope` 统一为来源名并支持日期范围；浏览器扩展握手协议 `protocol` 升至 v3，不匹配时停发并保留待发队列。字段统一为 `extensionIdentity` / `receiverIdentity`，X 页面协议升至 v5，B站页面协议升至 v5。
- 公开查询与管理命令 JSON 命名与语义收口：`day`、`overview`、`capture coverage`、`capture status`、`capture today`、`capture drift`、`check segment`、`export`、`rules`、`sync now` 统一使用蛇形命名与 `streams` / `stream` / `no_stream`；`capture status` 和 `capture today` 统一健康判定（通道持续断开同报 `attention` / `channel_down`），构建标识统一命名为 `build_identity`；`day` 与按日 `overview` 将行为活动计数拆为 `activities`、`rows` 仅记唯一主时间行数，远控时长从 `apps`、`titles`、`attention` 的 `active_ms` 同步扣除并附 `remote_ms`，手机 `touches` 无观测时输出 `null`；`events` 与通用读取按 `SourceTables` 固定唯一主时间，小米 `updated_at` 与 `rules list --json` 的 `at` 统一输出带偏移 ISO；`orisumi x` 支持 `--time-zone`、`rules edit [<key>]` 改为位置参数；`show`、`capture coverage` 和 `capture drift` 的设备标识统一为稳定设备键 `device`；`orisumi x` 与 `events` 的 X 统计去掉 `_json` 后缀；`export` 覆盖已有分段时复用同步的单调性与封存防回退规则；`orisumi sync now` 遇到配置或契约错误时改为写 stderr 并返回非零退出码。
- `rules` 改为 `Sampled + Global` 并新增逻辑版本 `version`。跨设备编辑和删除以 `(version, seq, stream_id)` 最大的记录为准，`at` 保留实际写入时间。
- Antigravity 的 `input_tokens` 统一包含缓存读取量。浏览器焦点按 Chrome / Edge 产品隔离并遵守缺段连续边界，Android 缺段不再把结转旧运行误推为活跃，`raw state` 在重连完整快照后恢复书签与下载的已确认基线。桌面停止采集文案明确说明恢复后仍可能补采扩展和本地日志留下的记录。
- `rule/titles`、`rule/devices`、`instance.json` 和 `xiaomi.json` 严格拒绝未知字段与重复键，Windows 任务文件拒绝重复键、允许未知字段，`rules edit` 禁止同时传入 `--file` 和 `--from-stdin`。
- `orisumi update` 连续更新同一版本的本地生产构建时按 `<版本>-local-<短提交>` 分别保留分段备份，不再覆盖上一份备份；更新完成后自动输出当前采集状态。
- `orisumi sync now` 新增 `--wait`，遇到正在进行的同步会话时自动等待其释放后再同步。
- Windows 托盘和窗口共用 `orisumi-app.exe`，各自在独立进程中运行。宿主更新后，托盘监听到 `app/manifest.json` 变更会自动重启，已打开的窗口可以继续使用，关窗后再打开就会使用新版本。
- `orisumi-dev release` 改用 `plan`、`verify`、`build` 和 `publish` 子命令。正式打包用 `release build`，上传用 `release publish`。本地生产 APK 改用 `release build --android --local`。远端 `on` 在槽位检出后回收本次同步的临时 Git 引用。

## [7.0.1] - 2026-12-26

- Mac 和 Windows 上，B 站播放先记已确认的 BV 号，迟到的详情可以补全同一次播放中已暂停或拖动过的片段。仍无法确认视频或分 P 时，每段保留原因和候选信息。[说明](https://github.com/shenxianovo/Orisumi/blob/v7.0.1/Docs/content/docs/capture/sources/bilibili.mdx#播放)

## [7.0.0] - 2026-12-26

**升级前请停采并备份。** 旧库需要手动迁到分段契约 3，安装包不自动迁移。桌面端首次从旧清单升级时，请使用[新包里的宿主](https://github.com/shenxianovo/Orisumi/blob/v7.0.0/Docs/content/docs/development/release.mdx#首次安装或从旧清单升级)。所有同步设备都升级后再恢复同步。

- `sync.json` 新增 `"share": false`，可让设备只收不发。省略时仍可双向同步。配置含未知字段或重载失败时，常驻进程暂停向新连接共享分段。[配置示例](https://github.com/shenxianovo/Orisumi/blob/v7.0.0/Docs/content/docs/overview/devices.mdx#配置与拓扑)
- 同步协议升级到 v3。握手检查分段契约，分段请求必须提供已有序号 `have`。安装、启动采集和同步时会拦截未迁移的旧库，导出时也会检查目标目录。
- 分段契约 3 按结构和字段定义识别变化，移除 `_kinds.version`。当前流指针和写入锁去掉 `v6.` 前缀。`_runs.collector_version` 和 `sync.session.peer_version` 分别改为 `collector_identity` 和 `peer_identity`。运行记录中的设备和配置字段统一为小驼峰命名。恢复旧备份时也需迁移分段和指针。
- 桌面和 Android 区分正式发布、本地生产构建和开发构建。桌面只显示一次产品版本，组件用 `identity` 标识。发布清单移除构建机路径 `source.checkout`。清单、`describe`、`capture status --json` 和漂移报告的字段有变化。
- 桌面端默认在已安装的主版本内查找更新，跨主版本可指定版本号。
- 用 C# 和 LINQ 可以查小米手环的压力和血氧，睡眠多了整段的血氧、心率变异性和呼吸率。[说明](https://github.com/shenxianovo/Orisumi/blob/v7.0.0/Docs/content/docs/query/linq.mdx)
- Windows 上读取同步配置、安装清单或当前分段指针时，允许同时替换或移除文件，避免更新和同步设置变更偶发失败。

## [6.12.0] - 2026-12-24

- 可以用 C# 和 LINQ 直接查询各来源的对象、事件和时间段，按自己的条件关联前台、音频和在席状态，或给睡眠记录分组。[示例](Docs/content/docs/query/linq.mdx)
- 桌面查询也会采用浏览器等其他来源记录的最新设备名。
- 你离开 VRChat 房间的那一秒加入的玩家，`day` 和 `overview` 也会计入同场人数，这次相处时长记为零。
- 移除 `orisumi macos timeline`。用 `orisumi events` 查前台和系统活动，`orisumi capture coverage` 查采集覆盖与通道中断，`orisumi raw` 查原始记录。

## [6.11.1] - 2026-12-24

- `orisumi events` 里 Codex 和 Antigravity 子 Agent 的工具调用，`data.session` 改为派出它的会话，能和 `said`、会话标题对上。

## [6.11.0] - 2026-12-24

- `orisumi-dev release --plan` 预览本轮要发的平台。macOS、Windows 和 Android 只打包有改动的平台，签名 APK 也可从 GitHub Release 下载。
- `orisumi-dev check` 中的 `Instance` 与 Windows 托管进程检查或 macOS 应用测试并行运行，缩短全套检查时间。
- 修复 Windows 上 `orisumi-dev release --verify` 和 `check` 重建开发工具时因 DLL 被占用而失败的问题，缩短两端 `Instance` 的检查时间。
- Windows 安装包不再包含调试符号，下载体积缩小约一半。
- Android 应用记录每次点击的时间、位置和按住时长，应用被系统停掉也不丢。需要 [Shizuku](Docs/content/docs/capture/sources/android.mdx#点击)，没在记录时应用里会提示。用 `orisumi events --source android --kind touch_press` 查看，`overview` 里有每天的次数。
- Android 应用换成 Material 3 界面：颜色跟随壁纸，支持深色，列表显示应用图标，下拉刷新。
- Android 同步时显示进度、新记录条数、流量和速度，可以中途停止。没发出去时写明是连不上、对方忙还是中途断开。显示条数需要电脑也更新到这个版本。
- 修复 Android 应用升级或手机重启后，第一次读取系统记录失败会让之后整段时间在 `day` 里显示为没有记录的问题。
- `orisumi raw` 的 `--where` 支持范围：数值和时间写 `字段:A..B`，文本和 BLOB 按长度写 `字段:length:A..B`，[写法](Docs/content/docs/query/raw.mdx#条件)。

## [6.10.0] - 2026-12-24

- `orisumi day` 和 `overview` 能读手机了：亮屏、锁屏、息屏和没有记录的时段分开，列出各应用在前台多久，[口径](Docs/content/docs/query/day.mdx#手机)里写了分屏、停在桌面不动和同时用电脑时怎么算。
- `orisumi events --source android` 默认列出使用时段和前台应用，逐条的系统事件加 `--kind usage` 查看。

## [6.9.0] - 2026-12-23

- 桌面端可同步接收 Android 设备的分段，用 `orisumi events --source android` 查看屏幕、锁屏和应用界面事件。
- `sync.json` 的 `sources` 写成空名单 `[]` 时只发送、不接收。原来空名单等于接收全部，要接收全部请去掉这一项。

## [6.8.0] - 2026-12-23

- 所有采集表和字段的说明都改成中文，[各来源](Docs/content/docs/capture/index.mdx)文档、原始数据页和分段库共用同一份。
- `orisumi update` 不再带着可视化站点，它改用 [`orisumi-dev publish viz`](Docs/content/docs/query/viz-service.mdx#更新) 单独上线。

## [6.7.0] - 2026-12-23

- Windows 新增 [VALORANT 采集](Docs/content/docs/capture/sources/valorant.mdx)，从国服和国际服日志回填匹配、选人、对局、回合、结算和组队记录。`events --source valorant --kind match_ended` 可查每局的地图、模式、英雄和胜负。
- 恢复[双许可证](Docs/content/docs/overview/index.mdx#许可)，代码采用 AGPL-3.0-only，文档正文和原创图解采用 CC BY-NC-SA 4.0，覆盖重写以来的所有版本。
- 可视化页面上看着能点的东西都能点了。左上角的每个数字都能打开：在电脑前的每一段、睡眠的各阶段、心率最高最低时在做什么、每段步行，「一个月」和「一年」里是每天的排行、工作日和周末的平均。画面里的睡眠、草地、心率线、轨道和月份的名字也能点。
- 可视化页面里点开自己说的一句话，能看到 Agent 的回复，也能打开整段对话。只有工具调用的轨道不再是空的。
- 可视化页面的「应用」里点一摞，看它每天和每个钟点各用了多久、最长的一次和访问最多的网站；在浏览器下面点一个网站，列出每次访问并标在画面里。
- 可视化页面里点窗口标题，直接坐进控制室看那一刻的屏幕；在控制室里点屏幕、小屏、手机、头显或键盘就凑近它；回放时点底部滚过的那句话就打开它。
- 可视化页面点大日期退到那个月，再点退到那一年；「原始数据」点左边的来源只看它的表。手机上手指点偏一点也算点中。
- 修复小米手环在睡眠过程中多次上报同一晚时，`events` 重复列出、`day` 和 `overview` 重复计数的问题，现在每晚只算最新的一条。

## [6.6.0] - 2026-12-23

- Mac 的正式发布新增独立的 Viz 包。已安装常驻服务的 Mac 随 `orisumi update` 一起更新站点，启动或登录检查失败会回滚。在「原始数据」里可以查看 Viz 和 CLI 版本。已安装 Viz 且从 6.5.0 升级时，首次需用新桌面包里的 `orisumi` 执行更新。
- Codex 开始记录实时语音会话的起止和双方的转写片段。转写片段暂不列入 `said` 和 `events` 的消息。
- Codex 语音结束时的自动交接说明不再算作人说的话，`said --agents` 仍可查看。
- 修复 B站播放中途换源或更换播放器时，视频和分 P 信息丢失、一次播放被拆成两次的问题。搜索页和首页的预览请求不再误报播放器缺少参数。
- B站重复查询关注关系，以及 X 的私信、链接安全检查、帖子遮罩和不可用帖子不再触发结构变化提示。
- 可视化页面可以在 Mac mini 上常驻运行。通过 Casdoor 登录后，Catnet 管理员和 QQ空间成员都能查看完整记录。
- 可视化页面重做成一个三维场景，打开就是今天。「一天」「一个月」「一年」「应用」是同一批方块的四种排法，代替「一天」「项目」「作息」三页；可以搜索、点开记录、突出一个应用或项目、回放一天。光照跟着钟点走，晚上六点后是夜里。页面自己更新，不用再点「刷新」。拖选一段时间再筛记录的做法去掉了。
- 可视化页面有了镜头：点开一样东西时凑近它、虚掉前后，点开轨道时从上面看整条；打开页面、切换视图和日期、回放一天时镜头跟着走；系统开了「减少动态效果」就直接到位。点开的内容不再装在白框里，直接写在画面上，由一条线连到它说的东西。
- 可视化页面用上了键盘、鼠标和步数：地上有一副大键盘，一天里每按一次就在那个键上垫高一点，颜色是当时的应用，点一个键看它的次数；吊机上有一间可以坐进去的控制室，屏幕、按键、心率和手机都是那一刻的样子，也可以按原速看。隔着远控窗口按的键、点的鼠标只算一次。
- 可视化页面的「原始数据」换成和场景一样的画法，也跟着昼夜变。「字段」把每张表画成一个箱子，一眼看出哪些字段没填上；新增「每天」，看每张表哪天写了多少、哪天断了，拖动底部的黄框看以前的日子。打开一张表时，每个字段是一条全部行数那么长的值，点一节就按它筛选；每天的行数可以直接点选。去掉了从未写入字段的清单和「有无读取器」的提示。进出这一页、换看法和打开表时，左边的数字滑进来，箱子和方块从地上长出来，不再突然出现。

## [6.5.0] - 2026-12-21

- 设备可以改名和合并：`orisumi rules edit --key rule/devices` 写明哪些主机算一台、叫什么，所有查询和可视化页面都按它显示。
- `day` 和 `events` 的 `attention` 新增 `agent`：终端、Claude、Codex、Antigravity 窗口的标题和某个会话的标题相同时，给出会话来源和 ID，可以直接交给 `said --session`。
- `attention` 的 `tab` 现在也认 Edge。
- 导入的 Heartbeat 历史里估算出来的活跃时间和 VRChat 启动标上 `estimated: true`，`day` 和 `overview` 新增 `active_estimated_ms`；可视化页面在过半是估算的日子写明「按键鼠估算」。
- 修复浏览器扩展重装后，同一份历史在新旧两个 `profile_id` 下各算一遍，访问、下载和书签数量翻倍的问题。
- 修复导入的历史里 macOS「屏幕共享」没被认成远控，两台设备的同一段时间都算进 `active_ms` 的问题。
- 修复 Claude Code 2.1.353 起，在 Claude 桌面应用里启动的程序派给 Claude 的活被 `said` 算成人说的话的问题。只对升级后新读到的日志生效。
- 可视化页面按应用的 ID 归并，换过名字的应用（如 `msedge` 和 `Microsoft Edge`）不再分成两行。
- X 私信里的帖子和操作不再触发「出现新字段」的提示；X 如果把会读取的帖子换成新结构，会报告 `schema_broken`。

## [6.4.0] - 2026-12-20

- `orisumi update` 改由下载的新版本执行安装。以前由旧版本执行，安装问题的修复要晚一个版本才生效。Windows 上从 6.3.1 或更早版本升级时仍是旧行为。
- macOS 上从 6.3.1 或更早版本升级，要直接运行新包里的程序，因为旧版 `orisumi update` 不认识改名后的菜单栏程序，会报 `expected main executable OrisumiApp`，不改动已装的版本。在放安装包和清单的目录里运行：`mkdir pkg && tar -xf orisumi-<版本>-osx-arm64.tar.gz -C pkg && pkg/host/Orisumi.app/Contents/MacOS/orisumi update <版本> --from .`
- 修复 macOS 上采集器启动后被系统拦下或立即退出，`update`、`install` 和 `capture start` 仍报告成功的问题。更新时会换回旧版本；更新前就没在运行的采集器不会挡住更新。
- macOS 菜单栏应用崩溃后会自动重新启动，从菜单退出则不会。
- macOS 系统设置的「登录项」里，各后台项改为显示实例和来源（如 `Orisumi browser`、`Orisumi Dev menu bar`），不再全叫 `orisumi`；「辅助功能」里开发实例显示为 `Orisumi Dev`。已有授权保留。
- 修复 `orisumi-dev dev loc` 把只引用一个项目的 C# 单文件测试计入 `Cross-module`，以及把 `#:include` 路径中的 `/*.cs` 当成注释开头而漏计后续代码的问题。
- 修复小米运动健康增量采集跳过整组数据，导致部分心率、血氧、压力、步数、热量和活动强度记录要等到每 6 小时一次的回查才补上的问题。
- 可视化页面重做，「概览」换成「一天」「项目」「作息」三页：「一天」把心率、睡眠、各设备的前台应用、每个项目的 Agent 对话、X、B站、VRChat 和下载画在同一条时间轴上，可以拖选时段、按行筛选和搜索；「项目」列出每天花在哪些项目、应用和网站上，搜索会重算每一格；「作息」把每天画在同一条 24 小时轴上。一天改从早上 6 点算起。
- `events` 的 X 和 B站改为列出本人做过的事：发帖、收到的回复、赞、书签、观看、投币、收藏和评论，带标题、作者和原文；几台设备补读到的同一件事只列一条。原先按表名输出的 `tweet`、`history_item` 等不再列出。
- 修复 Claude 会话中途换目录后，`said`、`day` 和 `events` 把整段对话算到子目录的问题。`cwd` 现在是会话开始时的目录。
- `said` 只输出 Codex 提问框里人填的答案，不再把注入 Claude 的系统提醒和别的会话派来的任务说明算成人说的话。
- `events` 的小米 `sleep` 改为从入睡到醒来的时段，`data.stages` 给出分期名称；跨零点的一晚在前后两天都能查到。

## [6.3.1] - 2026-12-19

- 修复 Chrome 关闭期间升级 Orisumi 后，旧后台脚本仍在运行，扩展面板只显示「…」和「–」、新增采集功能未生效的问题。开发实例切回用过的版本时也能再次自动重载。
- 修复 macOS 重新登录后再更新 Orisumi，菜单栏应用被系统拦下、不再启动的问题。更新后会确认它已启动，没启动就报错并换回旧版本。更新宿主时，正在运行的采集器也会重新注册，避免之后重启时被拦。

## [6.3.0] - 2026-12-18

- macOS 可用 `xiaomi login` 扫码启用国区小米运动健康采集。按实例启用，未配置的设备不启动。用 `events --source xiaomi` 按记录时间查看心率、睡眠、步数等明细，保留不同来源和历史修订。
- `orisumi-dev release` 支持 macOS 和 Windows 并行发布，检出 `origin/main` 对应提交的 detached HEAD 也能发布。发布包和清单保留在 `bin/release/`，上传中断后重跑会复用校验通过的文件。构建机可在上传期间用 `orisumi update --from` 离线更新。发布说明只取对应版本的变更记录。
- 新增 `orisumi-dev on`，同步当前工作树到另一台设备，核对 tree 后可在远端运行开发命令。
- `orisumi-dev check` 支持按名称筛选，末尾汇总通过数、失败项和总耗时。新增 NativeAOT 发布验证（可用 `orisumi-dev dev aot` 单独运行），macOS 还会检查可视化页面和文档站的类型。
- 修复：别的 Claude 会话派来的任务说明被 `said` 算成人说的话；现在默认不列，`--agents` 下标为 `agent:exec`。只对升级后新读到的日志生效。
- 采集 B站：记录播放（按进度分段，含分 P、倍速和是否可见）、点赞、投币、收藏、关注、追番、本人评论，以及打开消息中心时看到的回复和 @；每 4 小时在后台标签补读观看历史、最近点赞和投币、追番、关注与收藏夹。用 `orisumi events --source bilibili` 查看。扩展面板和详情页可立即补读、查看结果并开关自动补读，自动补读只在正式实例默认开启。Chrome 扩展新增 `webNavigation` 权限，用来在页面跳转后给播放收尾。
- 修复：X 较晚到达的旧响应会盖掉较新的点赞、书签和文件夹状态。补读被中断时现在记为失败，补读标签的访问照常排除。
- 采集 X 通知页里别人对本人的回复、引用和 @，只在打开通知页时记。
- 修复：X 主页改版后，新帖和转帖读不到，补读只能看到回复。现在补读全部帖子和转帖；置顶帖不再让补读提前停止。
- 采集 X 本人帖子的发布客户端（`tweet.client`）。升级后 X 的当前分段会因结构变化封存一次。

## [6.2.0] - 2026-12-17

- Chrome 扩展新增 `https://*.bilibili.com/*` 页面访问权限（直播、登录、支付子域除外）。B站采集处在观察阶段：只记网页请求了哪些接口、参数名和响应结构，不记任何内容，用 `orisumi capture drift` 查看。
- 可视化页面的概览改以「那天做了什么」为主：选中一天能看到 24 小时时间带（各设备的前台应用、对助手说话的时刻、VRChat）、按项目分组的助手会话和说过的话、去过的 VRChat 世界和下载；统计移到下半页。状态占比里的「活跃」不再含远控，和其他数字一致；重名设备附上采集的月份。没采键鼠的日子，活跃显示为「无法判断」，年历上是空心格子，不再显示成 0。时间带图例分成算进活跃和不算进活跃两行；重名设备的名字缩短到不被截断。
- `day` 和 `overview` 的桌面汇总新增 `unknown_ms`：采集器在跑，但判断不了人在不在的时长。
- 修复：`events` 的 VRChat 房间跨出所选时间时，`players` 把范围外才遇到的人也算进去。
- 修复：别的程序派给 Claude 的活（`entrypoint = sdk-cli`）被算成人说的话；现在 `said` 默认不列，`--agents` 下标为 `agent:exec`，`day`、`overview` 和 `events` 的提示数随之变少。
- 可视化页面分成「概览」和「原始数据」两层。原始数据列出每张表、每个字段填了多少和都是什么值，分清明确为空、明确清空、读不到和没提到；可以点值筛选、看原始行和解开的原文，把状态表还原到任意一刻，画出单个对象每个字段的变化。
- 新增 `orisumi raw`：`tables`、`values`、`rows`、`state` 按分段的自描述读任意一张原始表，供页面和 Agent 使用。
- 采集 X：Chrome 扩展新增 `https://x.com/*` 页面访问权限，记录点赞、书签及文件夹、转推、发帖、关注，以及所涉帖子的内容；每 4 小时在后台标签补读本人的书签、点赞和帖子。用 `orisumi events --source x` 查看。
- Chrome 扩展改名为 Orisumi（开发实例为 Orisumi Dev），换用 Orisumi 图标；点扩展图标打开面板，列出标签与窗口、浏览记录、下载、书签、X、B站各路的状态和最近送达时间，可立即补读 X；点「查看详情」或某一行打开详情页（也是扩展的选项页），看每路近 1 小时的送达柱图、送达与拒收条数、读取失败，以及 X 补读结果和本机自动补读开关。面板和详情页采用与可视化页面一致的外观，跟随系统深浅色；每一路的图标颜色就是它的状态：绿色正常，灰色等待或未连接，赭红需要注意。
- 新增 `orisumi capture drift`：列出采集器遇到的上游格式变化，包括认识的记录解析失败、没见过的记录类型或接口、已采记录里的新字段，以及某类事实以前每周都有、最近 7 天却没了。解析失败会让 `capture status` 和菜单栏显示需要注意，其余只计数。X 的失效信号现在也计入 `capture status` 的 `browser`。
- VRChat 日志格式、macOS 锁屏状态和音频归属接口、Windows 麦克风与摄像头使用记录变得无法解析时，`capture drift` 会列出，`capture status` 显示需要注意。
- 扩展图标反映状态：连不上本机 Orisumi 时变灰；上次 X 补读有失败、某一路读取失败或近 1 小时有拒收时，右上角加橙点。
- 采集 Claude 会话的接续关系（`session.derived_from`）、关联的 GitHub PR（`pull_request`）和 Claude Code 版本（`client_version`），以及拒绝工具调用、打断回复和撞上用量上限；采集 Codex 回合中止的原因。只对升级后新读到的日志生效。升级后 Claude 的当前分段会因结构变化封存一次。
- 桌面 `key_press.mods` 可为空，表示来源没有记录修饰键（导入的 Heartbeat 历史按键）。升级后桌面采集的当前分段会因结构变化封存一次。

## [6.1.0] - 2026-12-16

- `day` 和 `events` 的网页访问取观测到访问时的标题。后补的标题附 `title_observed_at`。缺段后不沿用旧的页面和书签标题。
- `events` 默认列出 Codex、Claude、Antigravity 的工具调用，合并子线程、跨会话和跨流的重复调用，保留多块消息里的各次调用。`--match` 可搜完整命令和参数。
- `overview`、`day` 和 `events` 的提示数与默认 `said` 统一。`said --around` 按显式给出的 `--from`、`--to` 限制上下文，锚点越界时报错。
- 新增本机可视化页面（`orisumi-dev dev viz`，http://127.0.0.1:3021）：按年或近 30 天画年历（活跃时长、按键、助手提示、网页访问、下载和书签、VRChat），分出没采集和为 0 的日子；每天每台设备的活跃与 idle（idle 按伴随事实分色，超过 2 小时的纯空闲可折叠）；选中一天看各设备明细；按键、提示、下载等统计；由 `events` 算出的作息热力图（几台设备同时活跃只算一次）、状态占比、应用排行和网站排行。数据只经 CLI 读取。
- `day`、`events` 在 `idle` 段标出本机音频输出、Agent 回合和 VRChat 的 VR 模式，`overview` 汇总各项时长。前台远控客户端与其他设备同时活跃的时间单列为 `remote_ms`，从客户端活跃总时长中扣除。
- 修复：有专用读取器的来源，读取器不读的表（音频会话、摄像头、权限访问、token 用量等）在 `day`、`overview` 和 `events` 里都看不到；现在 `day`、`overview` 在 `rows` 里计数，`events` 用 `--kind` 点名即可列出。
- 查询读出 VRChat：`day` 和 `overview` 新增 `vrchat`，列出每次启动、待过的房间和同场玩家及时长；`events` 列出启动、房间、同场玩家的时段，以及截图、视频、通知等事件。
- 新增 `orisumi events`：把一段时间里所有设备、所有来源的条目（在场、前台、访问、下载、书签、对话消息、会话，以及没有专用读取器的来源的每一行）按时间排开，能回查的条目带 `ref`；可按来源、类型和文字筛选，事后补读的条目标出 `observed_at`。
- 新增 `orisumi overview`：不带时间时列出全库每台设备、来源、表的行数和各时间字段的范围；带 `--from/--to` 时按天输出每台设备的在场与活跃时长、常用应用、按键/点击/应用切换次数、访问/下载/书签和 Agent 会话。
- 查询按来源读取器组织：没有专用读取器的来源（如 Sync）也会在 `day` 和 `overview` 的 `rows` 里按天显示行数。
- `day` 的前台段、访问、下载和 Agent 会话带上 `ref`，可用 `show` 回查；访问加上 `browser` 和 `profile_id`；`name` 改名为 `device_name`。
- `said` 的 `--from/--to` 可以写带时区偏移的时刻；`device` 改为设备键，另加 `device_name`。
- 修复：同一访问或下载在流重建后有两份时，`day` 取了后回填的那份；现在保留当场入库的那份。
- 修复：Chrome 重用下载 ID 而中间没采到删除时，`day` 漏掉前一次下载。
- 修复：Antigravity 的提示先入库、后补上发生时间时，按天统计可能在两天各计一次。
- 新增 `orisumi said`：按时间读出人对 Claude、Codex、Antigravity 说的话（可带助手回复），同一设备重放的流去重，每条附原始行定位；新增 `orisumi show` 按定位取回任一来源的原始行和压缩原行。
- 修复：`day` 的 Claude 提示数漏算旧版 Claude Code（无 `promptSource`）日志里人打的字。
- 新增 VRChat 采集（仅 Windows）：读取 VRChat 输出日志，记录每次启动的环境与设置、位置变化、同场玩家进出、换模型、视频、截图、贴纸、传送门、通知和审核消息。
- 移除一次性迁移命令 `orisumi migrate v5`。
- 修复：`export` 的目标是正在写入的存储时，覆盖当前流会丢掉快照之后写入的数据；现在拒绝写入这条流。
- 修复：`rules` 删除一条时间戳在未来的规则后，用同一 key 重建不生效。
- 修复：Claude 工具结果行同时带可见文本时，仍存了 `raw_zstd` 原行。
- 修复：Windows 一次前台切换写的应用、窗口和焦点行没有共享观测标识 `obs`；中断时结束窗口和清空焦点的两行也改为共享。
- 文档：采集原则改为 v6 写法（每类对象一张表，只写变了的列）；各页只保留读代码看不出的内容，字段表、命令表和检查清单改为链接代码。

## [6.0.0] - 2026-12-09

- 存储底层重写为 v6 分段 SQLite 契约：按 UTC 月与大小切分、封存段只读自描述、跨段自动 `carry`；新增 `orisumi check segment <path> [--json]` 校验工具。
- macOS、Windows、浏览器、Claude、Codex 与 Sync 全部迁移到 v6 分段流，新增 Antigravity 会话摘要与对话步骤采集；浏览器重连对下载和书签改为差异记录，人机对话保留脱敏后的 zstd 精简原件保险。
- `day`、`capture status`、`capture coverage` 与 `export` 全面切换到 v6 分段读取与导出；新增 `orisumi rules` 管理 `statements/` 中的声明与标题规则。
- Sync 升级至协议 v2，同步 `facts/`、`statements/`、`readings/` 三类权威流，封存段支持整文件 zstd 传输与旧修订归档至 `archive/superseded/`，`sync.json` 支持 `sources` 与 `since_days` 订阅过滤。
- 移除 v5 存储与旧 Schema 基础设施，新增一次性迁移命令 `orisumi migrate v5`（默认仅迁移本机数据，归档原件至 `archive/v5/`）；发布与自动更新切换至 `v6.*` 序列并修复 macOS `tar` 打包。

## [5.7.1] - 2026-12-03

- 修复：同步来其他设备的来源（如 Mac 上的 `windows`）后，`capture status` 和菜单栏把它当成本机未安装的采集器，总状态一直显示需要注意。

## [5.7.0] - 2026-12-03

- 新增设备间同步：采集器 `orisumi-sync` 按本机 `sync.json` 和对端点对点交换观测库，只传变了的页，每 30 分钟一轮并限速；记录每次会话、传输和两台设备的时钟偏差。`orisumi sync now` 立即同步一轮。

## [5.6.1] - 2026-12-02

- 替换 Windows 宿主前先结束本实例的窗口，避免打开的文件句柄阻塞目录改名。

## [5.6.0] - 2026-12-02

- Windows 托管进程与采集器改为提权运行，支持在前台为提权窗口时继续采集输入，并记录托管进程日志；新增鼠标按下配对视图。
- 双端状态窗口的时间线按本地日历绘制，并展示各数据库的运行记录与实时状态。

## [5.5.0] - 2026-12-01

- Windows 新增音频会话、摄像头和应用访问采集。
- 发布前用采集器实际升级流程核对数据库结构兼容，并加固构建、更新与导出校验。
- 修复 Windows 漏记按键释放、缩小读取失败范围并收敛未结束的应用时段；状态汇报补齐 `restarting`，拒绝未知存储与损坏指针，重定向输出统一写 UTF-8；`loc` 统计纳入 SQL、XAML 与 Swift 包。

## [5.4.0] - 2026-11-30

- 新增 Windows 状态窗口（WinUI 3），并在 macOS / Windows 窗口中展示各来源的通道异常。

## [5.3.1] - 2026-11-29

- 为时间范围查询补充索引、合并历史读取并减少采集器空闲唤醒。

## [5.3.0] - 2026-11-29

- Windows 解包前先解析目标符号链接路径，避免 `tar.exe` 拒绝经符号链接解压。

## [5.2.0] - 2026-11-29

- 支持按平台分别发布与更新，落地 Windows 生产安装、计划任务与常驻托管进程、桌面活动采集及托盘程序。
- 按目标 RID 选择平台实现并拆分桌面托管抽象；修复 Windows 进程读取期间原子换文件和注销收尾。

## [5.1.0] - 2026-11-22

- 新增 `orisumi day`，按设备和单日汇总在场状态、注意力、Agent 会话和读取期标题规则，并在文档站补充查询说明。
- 修复 macOS 缺少锁屏键时会话被误判为未知状态的问题。

## [5.0.0] - 2026-11-21

- 确立开发实例常驻验证 + 正式发布仅经已验证 GitHub Release 更新的发布模型。
