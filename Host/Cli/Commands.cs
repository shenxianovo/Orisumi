using System.CommandLine;
using System.Text;
using Orisumi.Capture.Hosting;
using Orisumi.Core;
using Orisumi.Query;

namespace Orisumi.Cli;

internal static partial class Commands
{
    internal static string HostBuild { get; } = BuildIdentity.Read(typeof(Commands).Assembly);

    private static partial DesktopServices? CurrentDesktop();
    internal static partial Task<int?> Forward(RootCommand root, string[] arguments);

    // System.CommandLine normally opens @name as a response file before matching options.
    internal static ParseResult Parse(RootCommand root, string[] args) =>
        root.Parse(args, args.Contains("--user") || args.Contains("--author")
            ? new ParserConfiguration { ResponseFileTokenReplacer = null } : null);

    internal static RootCommand Create(TextWriter? output = null, string? baseDirectory = null) =>
        Create(CurrentDesktop(), output ?? Console.Out, baseDirectory);

    internal static RootCommand Create(DesktopServices? desktop, TextWriter output, string? baseDirectory = null,
        string? productionRoot = null)
    {
        var store = new Option<string?>("--store")
        {
            Description = "采集存储目录，默认使用程序所属的实例。",
            Recursive = true,
        };
        // A mistyped store would otherwise read as one with no activity.
        store.Validators.Add(result =>
        {
            if (result.GetValueOrDefault<string?>() is { } path && !Instance.IsStore(path))
                result.AddError($"--store 不是 Orisumi 存储（没有 instance.json 或数据目录）：{path}");
        });
        var root = new RootCommand("Orisumi · 采集与查询") { store };
        root.HelpName = "orisumi";
        root.Options.OfType<VersionOption>().Single().Action = new ShowVersion(baseDirectory ?? AppContext.BaseDirectory, HostBuild, output);

        root.Add(Capture.CaptureCommand.Create(store, desktop, output, baseDirectory));
        root.Add(CheckCommand.Create(output));
        var json = new JsonOutput(bytes => output.WriteLine(Encoding.UTF8.GetString(bytes)));
        root.Add(DayCommand.Create(store, json));
        root.Add(OverviewCommand.Create(store, json));
        root.Add(EventsCommand.Create(store, json));
        root.Add(XCommand.Create(store, json));
        root.Add(SaidCommand.Create(store, json));
        root.Add(ShowCommand.Create(store, json));
        root.Add(RawCommand.Create(store, json));

        root.Add(RulesCommand.Create(store, output));

        var destination = new Argument<string>("destination") { Description = "分段快照的目标目录。" };
        var export = new Command("export", "导出所有权威数据流的 SQLite 分段快照。") { destination };
        export.SetAction(result => StoreExport.Write(result.GetValue(store) ?? Instance.DefaultRoot(), result.GetRequiredValue(destination), output));
        root.Add(export);

        var describe = new Command("describe", "输出宿主构建标识。");
        describe.SetAction(_ => new ProgramDescription("host", HostBuild).Write(output));
        root.Add(describe);

        if (desktop is null) return root;

        var release = new Argument<string>("release-dir");
        var install = new Command("install", "将发布目录安装到实例。") { release };
        install.SetAction((result, token) =>
        {
            var instance = Instance.Open(result.GetValue(store) ?? Instance.DefaultRoot());
            return InstallCommand.Run(instance, result.GetRequiredValue(release), desktop.Jobs(instance),
                desktop.Installation(instance), output, token);
        });
        root.Add(install);
        root.Add(UpdateCommand.Create(store, desktop, output, baseDirectory, productionRoot));
        return root;
    }
}
