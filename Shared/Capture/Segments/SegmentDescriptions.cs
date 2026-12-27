namespace Orisumi.Capture.Segments;

internal static class SegmentDescriptions
{
    internal static readonly IReadOnlyDictionary<string, string> Tables = new Dictionary<string, string>
    {
        ["_readme"] = "分段的读取约定",
        ["_segment"] = "数据流、设备、段号、修订号和时间范围",
        ["_kinds"] = "各业务表的结构、含义和限制",
        ["_fields"] = "业务字段的顺序、类型、单位、通道和含义",
        ["channel"] = "采集通道的可用与中断状态",
        ["_coverage"] = "快照、缺口与读取失败记录",
        ["_runs"] = "采集器每次运行的起止时间和确认进度",
        ["_confirmed"] = "抽样字段当前值的最后一次确认，每个值和字段原地更新",
        ["_progress"] = "读取游标等采集进度，原地更新"
    };

    internal static readonly IReadOnlyDictionary<string, string> Columns = new Dictionary<string, string>
    {
        ["seq"] = "流内写入序号，与来源和流 ID 共同组成 ref",
        ["obs"] = "同一次观测写入的批次编号",
        ["run"] = "采集运行 ID",
        ["at"] = "观测时间（UTC 毫秒）",
        ["via"] = "观测途径",
        ["key"] = "对象标识",
        ["op"] = "操作类型，set 写入变化，gone 表示对象消失，carry 继承上段基线",
        ["unknown"] = "本次读不到的字段列表",
        ["cleared"] = "来源明确清空的非文本字段列表",
    };

    internal static readonly IReadOnlyDictionary<string, string> SharedFields = new Dictionary<string, string>
    {
        ["_readme.singleton"] = "固定为 1，整段只有一行说明",
        ["_readme.text"] = "分段读取约定和公共字段说明",
        ["_segment.singleton"] = "固定为 1，整段只有一行元数据",
        ["_segment.contract_version"] = "分段契约版本",
        ["_segment.category"] = "数据类别，facts 为事实，statements 为声明，readings 为读出",
        ["_segment.stream_id"] = "数据流 ID",
        ["_segment.source"] = "来源或管线名称",
        ["_segment.segment_no"] = "流内段号，从 1 开始",
        ["_segment.revision"] = "同一段号的修订号，从 1 开始",
        ["_segment.schema_hash"] = "表结构与业务声明的校验值，包含业务表和字段说明",
        ["_segment.platform"] = "建段主机的平台",
        ["_segment.hardware_uuid"] = "采集设备的硬件 UUID，macOS 取平台 UUID，Windows 取 SMBIOS UUID",
        ["_segment.machine_guid"] = "Windows 安装的 MachineGuid",
        ["_segment.created_at"] = "建段时间",
        ["_segment.sealed_at"] = "封存时间，热段为 NULL",
        ["_segment.event_time_min"] = "最早事件时间",
        ["_segment.event_time_max"] = "最晚事件时间",
        ["_segment.observed_time_min"] = "最早观测时间",
        ["_segment.observed_time_max"] = "最晚观测时间",
        ["_segment.seq_min"] = "段内最小写入序号",
        ["_segment.seq_max"] = "段内最大写入序号",
        ["_segment.write_version"] = "段内单调递增的写事务版本号",
        ["_confirmed.value_seq"] = "本段写入该值的状态行序号",
        ["_confirmed.field"] = "确认的字段名",
        ["_confirmed.requested_at"] = "确认请求开始时间，未知时按 observed_at 排序",
        ["_confirmed.observed_at"] = "确认时的观测时间",
        ["_confirmed.confirmed_run"] = "取得确认的运行 ID",
        ["_confirmed.inherited"] = "是否从上一段结转（1）。本段再次确认后置为 0，延迟投递也按写入段区分",
        ["_kinds.observation"] = "观测方式，continuous 为连续观测，sampled 为离散抽样，event 为事件",
        ["_kinds.identity_scope"] = "对象身份适用范围，device 为设备，profile 为浏览器配置，account 为账号，global 为服务全局",
        ["_kinds.name"] = "业务表名",
        ["_kinds.shape"] = "表的形态，state 为状态，event 为事件",
        ["_kinds.carry"] = "跨段时是否继承状态（0/1）",
        ["_kinds.mode"] = "取数方式",
        ["_kinds.key_meaning"] = "对象键的含义或组成",
        ["_kinds.description"] = "表记录的内容",
        ["_kinds.limitations"] = "取数和解读的限制",
        ["_fields.kind"] = "所属业务表名",
        ["_fields.ordinal"] = "声明中的字段序号，从 0 开始",
        ["_fields.name"] = "字段名",
        ["_fields.sql_type"] = "SQL 列类型",
        ["_fields.unit"] = "字段单位",
        ["_fields.channel"] = "字段依赖的采集通道",
        ["_fields.together"] = "须一起观测的字段组名",
        ["_fields.empty_meaning"] = "来源明确给出空值时的含义",
        ["_fields.description"] = "字段记录的内容",
        ["channel.name"] = "采集通道名",
        ["channel.available"] = "通道是否可用（0/1），NULL 表示未报告",
        ["channel.mode"] = "通道的采集方式",
        ["channel.reason"] = "通道状态变化的原因",
        ["_coverage.scope"] = "覆盖记录适用的范围",
        ["_coverage.mode"] = "覆盖记录的类型或取数方式",
        ["_coverage.start_at"] = "区间起点或单次观测时刻",
        ["_coverage.end_at"] = "区间终点",
        ["_coverage.evidence"] = "判断覆盖情况的依据",
        ["_coverage.detail"] = "补充信息或错误详情",
        ["_runs.started_at"] = "本次运行开始时间",
        ["_runs.stopped_at"] = "运行结束时间，未确认结束时为 NULL",
        ["_runs.confirmed_until_at"] = "本次运行最近一次确认到的时间",
        ["_runs.stop_reason"] = "结束原因，completed 为正常结束，failed 为失败",
        ["_runs.error"] = "运行失败时的错误信息",
        ["_runs.collector_identity"] = "采集器构建标识",
        ["_runs.host_json"] = "运行时的主机、系统和用户信息（JSON）",
        ["_runs.config_json"] = "本次运行的配置（JSON）",
        ["_progress.scope"] = "读取进度的标识",
        ["_progress.value_json"] = "随事实一起提交的进度值（JSON）"
    };

    internal static string Column(string table, string column) =>
        SharedFields.GetValueOrDefault($"{table}.{column}") ?? Columns.GetValueOrDefault(column, "");

    internal static string Readme(StreamSchema schema) => $"""
        Orisumi 分段契约 {SegmentContract.Version}。未另注单位的时间戳为 UTC Unix 毫秒。同一段号取最高修订。
        封存段是独立且不可变的 SQLite 文件，热段可能有已提交的内容仍在 WAL 中。
        (stream_id, seq) 唯一定位一行业务、通道或覆盖记录。时钟回拨或补录历史事件时，seq 仍按写入顺序递增。

        事件表每次发生记一行。状态表按文本键写入变化。
        继承的基线保留原运行 ID 和观测时间。_fields 按声明顺序列出字段，非空 together 相同的字段一起观测。
        状态列为 NULL 且未列入 unknown 或 cleared 时沿用上次值。空文本 '' 是已知值。
        两个列表用逗号分隔字段名，无字段时为 NULL。列出的业务字段为 NULL。
        完整快照只写变化和消失，随后在 _coverage 记一个点。读取失败也记在 _coverage。
        按段号和 seq 顺序折叠，跨段时跳过重复基线。抽样字段的再次确认见 _confirmed。连续观测字段有效期止于下次变化、对象消失或运行结束
        （stopped_at，缺失时取 confirmed_until_at），再与查询的左闭右开区间和通道可用区间取交集。
        仅凭采集器在运行不能确定通道可用。
        """ + "\n\n" + string.Join("\n", Tables.Concat(Columns).Concat(SharedFields).Select(p => $"{p.Key}  {p.Value}")) +
        $"\n\n{schema.Category}/{schema.Source}: " + string.Join(", ", schema.Kinds.Select(k => k.Name));
}
