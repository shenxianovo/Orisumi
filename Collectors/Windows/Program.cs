using System.CommandLine;
using Orisumi.Capture.Hosting;
using Orisumi.Collectors.Windows;
using Orisumi.Core;

var store = CollectorCommand.StoreOption();
var root = CollectorCommand.Create(WindowsForeground.Collector, "Orisumi · Windows 采集", store,
    ["foreground", "--windows", "--input", "--microphone", "--audio-output", "--camera"]);
var seconds = new Argument<int?>("seconds") { Description = "采集秒数，省略时持续运行。", Arity = ArgumentArity.ZeroOrOne };
var windows = new Option<bool>("--windows") { Description = "采集窗口焦点和标题。" };
var input = new Option<bool>("--input") { Description = "采集按键和鼠标按钮。" };
var threshold = new Option<int>("--afk-threshold") { Description = "进入离开状态前的无输入秒数。", DefaultValueFactory = _ => 300 };
var microphone = new Option<bool>("--microphone") { Description = "采集各进程的麦克风占用状态。" };
var audioOutput = new Option<bool>("--audio-output") { Description = "采集各进程的音频输出状态。" };
var camera = new Option<bool>("--camera") { Description = "采集摄像头设备的占用状态。" };
var foreground = new Command("foreground", "监听 Windows 前台活动。") { seconds, windows, input, threshold, microphone, audioOutput, camera };
foreground.SetAction((result, cancellation) =>
{
    var duration = result.GetValue(seconds);
    var idle = result.GetValue(threshold);
    if (duration is <= 0 || idle <= 0) throw new ArgumentException("seconds 和 --afk-threshold 必须是正整数。");
    return WindowsForeground.Run(result.GetValue(store) ?? Instance.DefaultRoot(), duration, result.GetValue(windows), result.GetValue(input), idle,
        new(result.GetValue(microphone), result.GetValue(audioOutput), result.GetValue(camera)), cancellation);
});
root.Add(foreground);
return await CollectorCommand.Run(root, args);
