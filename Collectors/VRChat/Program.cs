using System.CommandLine;
using Orisumi.Capture.Hosting;
using Orisumi.Collectors.VRChat;
using Orisumi.Core;

var store = CollectorCommand.StoreOption();
var capture = new Command("capture", "持续轮询 VRChat 输出日志并增量导入。");
capture.SetAction((result, token) =>
    CaptureLifetime.Run(stop => VRChatCollector.Watch(result.GetValue(store) ?? Instance.DefaultRoot(), stop), token));
var root = CollectorCommand.Create(VRChatCollector.Collector, "Orisumi · VRChat 日志采集", store, ["capture"]);
root.Add(capture);
return await CollectorCommand.Run(root, args);
