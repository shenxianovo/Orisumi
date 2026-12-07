using System.CommandLine;
using Orisumi.Capture.Hosting;
using Orisumi.Collectors.Antigravity;
using Orisumi.Core;

var store = CollectorCommand.StoreOption();
var capture = new Command("capture", "持续监听 Antigravity 会话并增量导入。");
capture.SetAction((result, token) =>
    CaptureLifetime.Run(stop => AntigravityCollector.Watch(result.GetValue(store) ?? Instance.DefaultRoot(), stop), token));
var root = CollectorCommand.Create(AntigravityCollector.Collector, "Orisumi · Antigravity 会话采集", store, ["capture"]);
root.Add(capture);
return await CollectorCommand.Run(root, args);
