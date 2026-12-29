using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Orisumi.Core;

namespace Orisumi.Collectors.Xiaomi;

internal sealed record Session(string Account, string Cookies, string Security);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record Settings(DateOnly From)
{
    private static readonly XiaomiJson ConfigJson = new(new JsonSerializerOptions(JsonSerializerDefaults.Web)
        { AllowDuplicateProperties = false });

    internal static Settings Parse(ReadOnlySpan<byte> json)
    {
        var settings = JsonSerializer.Deserialize(json, ConfigJson.Settings);
        if (settings == null || settings.From == default) throw new InvalidDataException("xiaomi.json 缺少 from。");
        return settings;
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(Session))]
[JsonSerializable(typeof(Settings))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(Cursor))]
[JsonSerializable(typeof(RevisionHour))]
internal partial class XiaomiJson : JsonSerializerContext;

internal static class Keychain
{
    internal static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    // Instance names alone can be reused by fixtures and other stores.
    private static string Service(Store store) => "Orisumi.xiaomi." + Hash(store.Root);

    internal static async Task<Session> Read(Store store, CancellationToken stop)
    {
        var text = await Security(["find-generic-password", "-a", "miothealth", "-s", Service(store), "-w"], null, stop);
        try
        {
            return JsonSerializer.Deserialize(Convert.FromBase64String(text), XiaomiJson.Default.Session) is
                { Account.Length: 64, Cookies.Length: > 0, Security.Length: > 0 } result ? result : throw new LoginRequired();
        }
        catch (Exception e) when (e is FormatException or JsonException) { throw new LoginRequired(); }
    }

    internal static async Task Save(Instance instance, Session session, CancellationToken stop)
    {
        var encoded = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(session, XiaomiJson.Default.Session));
        // Never place secrets on the command line or forward security's interactive output to the log.
        await Security(["-i"], $"add-generic-password -U -a miothealth -s {Service(instance.Store)} -l Orisumi-{instance.Name}.xiaomi -w {encoded}", stop);
        if (await Read(instance.Store, stop) != session) throw new IOException("未能写入小米运动健康会话。");
    }

    private static async Task<string> Security(string[] args, string? input, CancellationToken stop)
    {
        var start = new ProcessStartInfo("/usr/bin/security")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("无法访问钥匙串。");
        using var cancel = stop.Register(() => { if (!process.HasExited) process.Kill(); });
        var output = process.StandardOutput.ReadToEndAsync(stop);
        var error = process.StandardError.ReadToEndAsync(stop);
        if (input != null) await process.StandardInput.WriteLineAsync(input);
        process.StandardInput.Close();
        await process.WaitForExitAsync(stop);
        await error;
        if (process.ExitCode != 0) throw new LoginRequired();
        return (await output).Trim();
    }
}
