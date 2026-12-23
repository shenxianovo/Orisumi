using System.CommandLine;
using Orisumi.Core;

namespace Orisumi.Dev;

internal static class DevCommand
{
    internal const string DocsDirectory = "Docs";
    internal const string VizDirectory = "Viz";
    internal const string ExtensionDirectory = "Collectors/Browser/Extension";

    internal static Command Create()
    {
        var configuration = new Option<string>("--configuration", "-c")
        {
            Description = ".NET 构建配置。",
            DefaultValueFactory = _ => "Debug",
        };
        configuration.AcceptOnlyFromAmong("Debug", "Release");
        var build = new Command("build", "构建当前平台的宿主、开发工具与采集器。") { configuration };
        build.SetAction(async (result, token) =>
        {
            var root = Repository.Require();
            foreach (var target in DevPlatform.BuildTargets(root))
            {
                var code = await Development.Run("dotnet", root, token, "build", target,
                    "--configuration", result.GetRequiredValue(configuration));
                if (code != 0) return code;
            }
            return 0;
        });

        var store = DevInstance.StoreOption("--dev-store");
        var components = new Argument<string[]>("component") { Arity = ArgumentArity.ZeroOrMore };
        var aot = new Command("aot", "验证当前平台的 NativeAOT 发布，跳过与开发实例一致的组件。") { store, components };
        aot.SetAction((result, token) => ReleaseBuild.CheckAot(Repository.Require(), result.GetRequiredValue(store),
            result.GetRequiredValue(components), Platforms.CurrentRid, RunProcess.Dotnet, Console.Out, token));

        var docs = new Command("docs", "启动本地文档站 http://127.0.0.1:3020/docs，或管理文档站。");
        docs.Add(SchemaDocs.Create());
        docs.SetAction((_, token) => Development.Run("npm", Path.Combine(Repository.Require(), DocsDirectory), token, "run", "dev"));
        AddNpmCommand(docs, "install", "安装锁定版本的文档站依赖。", DocsDirectory, "ci");
        AddNpmCommand(docs, "check", "检查文档站类型和路由。", DocsDirectory, "run", "types:check");
        AddNpmCommand(docs, "build", "生成文档站生产构建。", DocsDirectory, "run", "build");
        AddNpmCommand(docs, "start", "运行已构建的文档站：http://127.0.0.1:3020/docs。", DocsDirectory, "start");

        var viz = new Command("viz", "启动本机可视化页面 http://127.0.0.1:3021，或管理它的依赖。");
        viz.SetAction(async (_, token) =>
        {
            var root = Repository.Require();
            // The page and the CLI it calls come from the same checkout; the data is the production store, only read.
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ORISUMI_BIN")))
            {
                var (code, assembly) = await SourceLauncher.Build(Path.Combine(root, Repository.CliProject), token);
                if (code != 0) return code;
                Environment.SetEnvironmentVariable("ORISUMI_BIN", assembly);
            }
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ORISUMI_STORE")))
                Environment.SetEnvironmentVariable("ORISUMI_STORE", Instance.ProductionRoot());
            return await Development.Run("npm", Path.Combine(root, VizDirectory), token, "run", "dev");
        });
        AddNpmCommand(viz, "install", "安装锁定版本的可视化页面依赖。", VizDirectory, "ci");
        AddNpmCommand(viz, "check", "检查可视化页面的类型。", VizDirectory, "run", "types:check");

        return new Command("dev", "环境安装、构建、Android 打包、文档站、可视化页面与行数统计。") { SetupCommand.Create(), build, aot, AndroidBuild.Create(), docs, viz, Loc.LocCommand.Create() };
    }

    private static void AddNpmCommand(Command parent, string name, string description, string directory, params string[] arguments)
    {
        var command = new Command(name, description);
        command.SetAction((_, token) => Development.Run("npm", Path.Combine(Repository.Require(), directory), token, arguments));
        parent.Add(command);
    }
}
