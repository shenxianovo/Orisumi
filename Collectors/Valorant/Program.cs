using System.CommandLine;
using Orisumi.Capture.Hosting;
using Orisumi.Collectors.Valorant;
using Orisumi.Core;

var store = CollectorCommand.StoreOption();
var capture = new Command("capture", "轮询无畏契约国服和 VALORANT 国际服的游戏日志。");
capture.SetAction((result, token) =>
    CaptureLifetime.Run(stop => ValorantCollector.Watch(result.GetValue(store) ?? Instance.DefaultRoot(), stop), token));
var root = CollectorCommand.Create(ValorantCollector.Collector, "Orisumi · VALORANT 日志采集", store, ["capture"]);
root.Add(capture);
return await CollectorCommand.Run(root, args);
