using Orisumi.Capture.Segments;

namespace Orisumi.Capture.Schemas;

internal static class LogSchema
{
    internal static KindSpec SourceFile(string keyMeaning, string description) =>
        new("source_file", ObservationKind.Continuous, IdentityScope.Device, true, "replay", keyMeaning,
            description, "", [
                new("path", "TEXT", "观测到的源文件路径"),
                new("kind", "TEXT", "文件状态变化类型"),
                new("file_identity", "TEXT", "物理文件标识"),
                new("previous_offset", "INTEGER", "变化前最后提交的字节偏移量"),
                new("observed_length", "INTEGER", "观测到的文件长度（字节）")]);
}
