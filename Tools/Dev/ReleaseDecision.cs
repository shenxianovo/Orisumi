using Orisumi.Core;
using Orisumi.Desktop;

namespace Orisumi.Dev;

internal readonly record struct ReleaseAsset(bool Uploaded, string? Digest)
{
    internal bool Matches(string sha256) =>
        Uploaded && string.Equals(Digest, "sha256:" + sha256, StringComparison.OrdinalIgnoreCase);
}

internal enum ReleaseTarget { SkipUnchanged, Desktop, Android }
internal enum Preparation { AlreadyPublished, Build, ReuseLocal }
[Flags]
internal enum Publication { LocalOnly = 0, AlreadyPublished = 1, UploadPackage = 2, UploadManifest = 4 }

internal sealed record ReleaseDecision(Version Version, string Rid, bool NoUpload)
{
    internal string Tag => $"v{Version}";
    private string Prefix => ReleaseVersion.AssetPrefix(Version, Rid);
    internal string PackageName => Prefix + (Rid == ReleasePlan.Android ? ".apk" : ReleaseArchive.Extension);
    internal string ManifestName => Prefix + ".json";

    internal const string Main = "refs/remotes/origin/main";

    internal static void RequireMain(string head, string reference)
    {
        if (reference != $"{Main} {head}") throw new InvalidDataException("HEAD 必须等于 origin/main。请先推送提交，再发布。");
    }

    internal void RequireTag(string head, string? tagCommit, bool inferred)
    {
        if (tagCommit is not null && tagCommit != head)
            throw new InvalidDataException(inferred
                ? $"{ReleaseChangelog.FileName} 顶部版本 {Tag} 已指向更早的提交。请先在 {ReleaseChangelog.FileName} 中添加新版本节。"
                : $"标签 {Tag} 指向的提交与 HEAD 不同。");
    }

    internal ReleaseTarget Target(bool changed) => !changed ? ReleaseTarget.SkipUnchanged :
        Rid == ReleasePlan.Android ? ReleaseTarget.Android : ReleaseTarget.Desktop;

    internal ReleaseManifest RequireDev(IReadOnlyDictionary<string, string> identities, ReleaseManifest? installed)
    {
        var differences = identities.Keys.Union(installed?.Components.Keys.AsEnumerable() ?? [], StringComparer.Ordinal)
            .Where(name => installed?.Platform != Rid ||
                identities.GetValueOrDefault(name) != installed.Components.GetValueOrDefault(name)?.Identity)
            .Order(StringComparer.Ordinal).ToArray();
        if (installed is null || differences.Length > 0)
            throw new InvalidDataException($"开发实例的组件标识不匹配：{string.Join(", ", differences)}。请先运行 orisumi-dev deploy。");
        return installed;
    }

    internal bool CanReuse(ReleaseManifest release, ReleaseSource source, ReleaseManifest installed) =>
        release.Channel == "release" && release.Version == Version.ToString() && release.Components.ContainsKey("host") &&
        release.Source is { Clean: true } && release.Source.Commit == source.Commit &&
        installed.HasSameComponents(release) && release.Package?.Name == PackageName;

    internal Preparation Prepare(bool reusable, IReadOnlyDictionary<string, ReleaseAsset>? assets)
    {
        if (Rid == ReleasePlan.Android)
            return assets?.GetValueOrDefault(PackageName).Uploaded == true ? Preparation.AlreadyPublished : Preparation.Build;
        if (reusable) return Preparation.ReuseLocal;
        if (assets?.GetValueOrDefault(ManifestName).Uploaded == true)
            throw new InvalidDataException($"发布 {Tag} 已有 {Rid} 的清单，本地没有可复用的发布包。");
        return Preparation.Build;
    }

    // Recheck the assets after building. Another publisher may have created the release meanwhile.
    internal Publication Publish(IReadOnlyDictionary<string, ReleaseAsset> assets, string packageHash, string? manifestHash = null)
    {
        var package = assets.GetValueOrDefault(PackageName);
        if (Rid == ReleasePlan.Android)
        {
            if (NoUpload) return Publication.LocalOnly;
            if (!package.Uploaded) return Publication.UploadPackage;
            if (!package.Matches(packageHash))
                throw new InvalidDataException($"发布 {Tag} 已有不同的 {PackageName}。");
            return Publication.AlreadyPublished;
        }

        var manifest = assets.GetValueOrDefault(ManifestName);
        if (manifest.Uploaded && (!package.Matches(packageHash) || manifestHash is null || !manifest.Matches(manifestHash)))
            throw new InvalidDataException($"发布 {Tag} 已有 {Rid} 的清单，远端清单或发布包与本地不一致。");
        if (NoUpload) return Publication.LocalOnly;
        if (manifest.Uploaded) return Publication.AlreadyPublished;
        return package.Matches(packageHash) ? Publication.UploadManifest : Publication.UploadPackage | Publication.UploadManifest;
    }
}
