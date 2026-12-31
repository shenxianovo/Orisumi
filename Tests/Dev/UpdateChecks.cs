using System.CommandLine;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Orisumi.Capture.Schemas;
using Orisumi.Capture.Segments;
using Orisumi.Cli;
using Orisumi.Cli.Capture;
using Orisumi.Core;
using Orisumi.Desktop;
using Orisumi.Dev;

internal sealed partial class InstanceChecks
{
    private async Task Update()
    {
        var jobs = new MemoryJobs();
        var platform = new FixtureInstallation(jobs);
        var prod = Instance.Create(Under("update prod"), "prod");
        var dev = Instance.Create(Under("update dev"), "dev");
        var store = prod.Store;
        var assets = Directory.CreateDirectory(Under("update assets")).FullName;
        string databaseId, secondId, observation, otherStream;
        using (var codex = new SegmentStreamWriter(store.Root, CodexSchema.Schema, "fixture"))
            (databaseId, observation) = (codex.StreamId, codex.CurrentPath);
        using (var claude = new SegmentStreamWriter(store.Root, ClaudeSchema.Schema, "fixture"))
            (secondId, otherStream) = (claude.StreamId, claude.CurrentPath);
        using (var connection = Open(otherStream))
            Sql(connection, """INSERT INTO _progress VALUES ('first','123')""");
        using var writer = Open(observation);
        Check(Sql(writer, "PRAGMA journal_mode=WAL") is "wal", "fixture must use WAL");
        Sql(writer, "PRAGMA wal_autocheckpoint=0");
        var baseline = DatabaseHash(observation);
        Sql(writer, "INSERT INTO _progress VALUES ('first','123')");
        Check(DatabaseHash(observation) == baseline, "fixture row is in WAL");

        Assets("5.0.1", 'a');
        Assets("5.1.0", 'a');
        Assets("5.2.0", 'c');
        Assets("5.10.0", 'd');
        await FutureUpdate();
        await FirstUpdate();
        using var output = new StringWriter();
        await ExpectAsync<ArgumentException>(() => UpdateCommand.Run(dev, null, assets, platform, output, default), "prod");
        var archive = Asset("5.0.1", "tar.zst");
        File.Move(archive, archive + ".original");
        File.WriteAllText(archive, "tampered");
        await ExpectAsync<InvalidDataException>(() => Apply("5.0.1"), "安装包 SHA-256");
        File.Move(archive + ".original", archive, overwrite: true);
        Check(!File.Exists(store.Manifest) && !Directory.Exists(store.Backups), "hash refusal leaves the store unchanged");

        await Apply("v5.0.1");
        Check(output.ToString().Contains($"Installed 5.0.1.{Environment.NewLine}status 5.0.1") &&
            platform.StatusHosts.SequenceEqual([store.HostExecutable]), "first install prints status from the installed host");
        using var status = new StringWriter();
        await CaptureStatus.Write(prod, jobs, true, status, default);
        using var prodStatus = JsonDocument.Parse(status.ToString());
        Check(prodStatus.RootElement.GetProperty("version").GetString() == "5.0.1", "status reports the installed release version");
        Check(output.ToString().Contains("Installed 5.0.1.") && ReleaseManifest.ReadInstalled(store)?.InstalledAtUtcMs is > 0 &&
            !Directory.Exists(store.Backups), "a first install has no earlier version to back up");
        Check(platform.Installers is [var installer] && !DirectoryPaths.Contains(DirectoryPaths.Resolve(store.App), installer),
            "the downloaded host installs its own release");
        await CaptureStartup.Start(prod, jobs, output, default);
        jobs.Changes.Clear();

        File.Delete(Asset("5.1.0", "tar.zst"));
        var before = File.ReadAllText(store.Manifest);
        using var cliOutput = new StringWriter();
        var command = Commands.Create(new DesktopServices(_ => jobs, _ => platform), cliOutput);
        Check(await command.Parse(["--store", store.Root, "update", "5.1.0", "--from", assets]).InvokeAsync() == 0 &&
            cliOutput.ToString().Contains("up to date") && File.ReadAllText(store.Manifest) == before && jobs.Changes.Count == 0 &&
            platform.StatusHosts.Count == 1,
            "update --from exits before opening the archive when package identities already match");

        Sql(writer, "INSERT INTO _progress VALUES ('second','123')");
        platform.StatusCode = 7;
        await Apply("5.2.0");
        Check(output.ToString().Contains("Updated 5.0.1 -> 5.2.0.") && output.ToString().Contains("capture status") &&
            output.ToString().Contains("退出码 7"), "status failure leaves the update successful");
        platform.StatusCode = 0;
        using var localVersion = new StringWriter();
        Check(await Commands.Create(localVersion, store.Host).Parse(["--version"]).InvokeAsync() == 0 &&
            localVersion.ToString().Trim() == "5.2.0 (local · 01234567*)",
            "a full update changes the local product version");
        using var recorded = JsonDocument.Parse(File.ReadAllText(store.Manifest));
        Check(!recorded.RootElement.TryGetProperty("components", out _) &&
            recorded.RootElement.GetProperty("installedAtUtcMs").GetInt64() > 0 &&
            recorded.RootElement.GetProperty("identity").GetString() == new string('c', 40) &&
            recorded.RootElement.GetProperty("files").GetProperty("collectors/browser/extension/manifest.json").GetString()?.Length == 64,
            "the installed manifest stores one identity and package-relative hashes");
        var restarts = Platforms.Collectors(Platforms.CurrentRid).Where(store.CollectorEnabled).Select(name => "set " + name).Order();
        Check(Snapshot("5.0.1-local-01234567", "codex", databaseId) == "first,second" &&
            jobs.Changes.Order().SequenceEqual(restarts),
            "updating snapshots current observations, including WAL contents, and restarts active collectors");
        Check(Snapshot("5.0.1-local-01234567", "claude", secondId) == "first", "backup includes the second source");
        Check(Directory.GetDirectories(store.Backups).Length == 1, "the backup is retained");

        platform.InstallCode = 1;
        var installed = File.ReadAllText(store.Manifest);
        output.GetStringBuilder().Clear();
        await ExpectAsync<IOException>(() => Apply("5.10.0"), "5.10.0");
        Check(File.ReadAllText(store.Manifest) == installed && !output.ToString().Contains("Updated") && platform.StatusHosts.Count == 2,
            "a failed installer fails the update without querying status");
        platform.InstallCode = 0;

        Sql(writer, "INSERT INTO _progress VALUES ('third','123')");
        Assets("7.0.0", 'f');
        await Apply(null);
        Check(output.ToString().Contains($"Updated 5.2.0 -> 5.10.0.{Environment.NewLine}status 5.10.0"),
            "host upgrade prints new status after the version");
        const string original = "5.2.0-local-01234567";
        var retry = Path.GetFileName(Directory.GetDirectories(store.Backups, original + "-*").Single());
        Check(output.ToString().Contains("Updated 5.2.0 -> 5.10.0") &&
            retry.Length == original.Length + 15 && retry[(original.Length + 1)..].All(char.IsAsciiDigit) &&
            Snapshot(original, "codex", databaseId) == "first,second" &&
            Snapshot(retry, "codex", databaseId) == "first,second,third" &&
            Directory.GetDirectories(store.Backups).Length == 2,
            "local latest stays in the installed major and a retry preserves the failed attempt's snapshot");

        var localBuild = ReleaseManifest.Read(store.Manifest);
        var localId = new string('e', 40);
        (localBuild with { Identity = localId }).Write(store.Manifest);
        await Apply(null);
        Check(ReleaseManifest.Read(store.Manifest).Identity == localId,
            "automatic update must preserve a local build with the same version");

        await Apply("5.0.1");
        Check(output.ToString().Contains("Updated 5.10.0 -> 5.0.1") &&
            ReleaseManifest.Read(store.Manifest).Version == "5.0.1" &&
            Directory.GetDirectories(store.Backups).Select(Path.GetFileName).Order().SequenceEqual(["5.10.0-local-01234567", retry]),
            "an explicit downgrade updates normally and prunes all but the two most recent snapshots");
        Check(Snapshot("5.10.0-local-01234567", "claude", secondId) == "first", "a copied database is still present in the newest backup");
        (ReleaseManifest.Read(store.Manifest) with { Channel = "release" }).Write(store.Manifest);
        jobs.Changes.Clear();
        await Apply("5.0.1");
        Check(ReleaseManifest.Read(store.Manifest).Channel == "local" && jobs.Changes.Order().SequenceEqual(restarts) &&
            Directory.Exists(Path.Combine(store.Backups, "5.0.1")),
            "changing the channel of the same build installs the requested package");
        Assets("6.0.0", 'a');
        await Apply("6.0.0");
        Check(ReleaseManifest.Read(store.Manifest).Version == "6.0.0", "identical inputs must not prevent a major upgrade");
        var manual = Directory.CreateDirectory(Path.Combine(store.Backups, "manual")).FullName;
        var manualLocal = Directory.CreateDirectory(Path.Combine(store.Backups, "8.0.0-local-manual")).FullName;
        var manualKeep = Directory.CreateDirectory(Path.Combine(store.Backups, "8.0.0-local-01234567-keep")).FullName;
        foreach (var keep in new[] { manual, manualLocal, manualKeep })
            Directory.SetLastWriteTimeUtc(keep, DateTime.UnixEpoch);
        foreach (var (id, host) in new[] { ('a', 'a'), ('b', 'b'), ('c', 'c') })
        {
            Assets("8.0.0", host, new string(id, 40));
            Check(await command.Parse(["--store", store.Root, "update", "8.0.0", "--from", assets]).InvokeAsync() == 0 &&
                ReleaseManifest.Read(store.Manifest).Source.Commit == new string(id, 40), "explicit local update installs the requested commit");
            Sql(writer, $"INSERT INTO _progress VALUES ('{id}','123')");
        }
        // Identical package inputs with only a newer commit hash are treated as up to date.
        Assets("8.0.0", 'c', new string('d', 40));
        Check(await command.Parse(["--store", store.Root, "update", "8.0.0", "--from", assets]).InvokeAsync() == 0 &&
            ReleaseManifest.Read(store.Manifest).Source.Commit == new string('c', 40),
            "same-version local update skips when package identities match");
        Check(Directory.GetDirectories(store.Backups).Select(Path.GetFileName).Order()
                .SequenceEqual(["8.0.0-local-01234567-keep", "8.0.0-local-aaaaaaaa", "8.0.0-local-bbbbbbbb", "8.0.0-local-manual", "manual"]) &&
            Snapshot("8.0.0-local-aaaaaaaa", "codex", databaseId) == "first,second,third,a" &&
            Snapshot("8.0.0-local-bbbbbbbb", "codex", databaseId) == "first,second,third,a,b",
            "same-version updates preserve the last two local commits and leave manual backups alone");
        File.Delete(otherStream);
        using var exported = new StringWriter();
        Check(StoreExport.Write(store.Root, Under("export after update"), exported) == 0, "export after update");
        using var json = JsonDocument.Parse(exported.ToString());
        Check(json.RootElement.GetProperty("segments").EnumerateArray().Single().GetProperty("stream").GetString() == databaseId,
            "export only reads observations, excluding all backup databases");
        Console.WriteLine("PASS: local updates, up-to-date shortcut, hash refusals, backups, pruning, downgrade and export");

        Task Apply(string? version) => UpdateCommand.Run(prod, version, assets, platform, output, default);
        string Asset(string version, string extension) => Path.Combine(assets, $"orisumi-{version}-{Platforms.CurrentRid}.{extension}");

        void Assets(string version, char hostId, string? commit = null)
        {
            var directory = Package("update-release-" + version + commit, prod, version, hostId);
            var release = ReleaseManifest.Read(Path.Combine(directory, ReleaseManifest.FileName));
            if (commit is not null)
                release = release with { Source = release.Source with { Commit = commit } };
            Pack(directory, release);
        }

        void Pack(string directory, ReleaseManifest release)
        {
            var version = release.Version!;
            var path = Asset(version, "tar.zst");
            release.Write(Path.Combine(directory, ReleaseManifest.FileName));
            ReleaseBuild.Pack(directory, path, default);
            (release with { Package = new(Path.GetFileName(path), ReleaseManifest.HashFile(path)) }).Write(Asset(version, "json"));
        }

        async Task FutureUpdate()
        {
            const string version = "8.1.0";
            var target = Instance.Create(Under("future update"), "prod");
            // Stop at the new installer instead of running today's InstallCommand on its layout.
            var future = new FixtureInstallation { InstallCode = 23 };
            Task Run() => UpdateCommand.Run(target, version, assets, future, TextWriter.Null, default);
            var directory = Package("future release", target, version, 'b');
            var release = ReleaseManifest.Read(Path.Combine(directory, ReleaseManifest.FileName));
            Directory.Move(Path.Combine(directory, "collectors", "browser"), Path.Combine(directory, "collectors", "firefox"));
            var executable = Store.HostExecutableIn(Path.Combine(directory, "host"));
            var description = Path.Combine(Path.GetDirectoryName(executable)!, "describe.json");
            File.WriteAllText(description, $$"""{"name":"host","identity":"{{release.Identity}}","arguments":["capture"]}""");
            release = release with { Files = ReleaseManifest.HashFiles(directory) };

            Pack(directory, release);
            var asset = Asset(version, "json");
            var external = ReleaseManifest.Read(asset);
            foreach (var unsafePath in new[] { "../escape", @"host\escape" })
            {
                (external with { Files = new(external.Files) { [unsafePath] = new string('0', 64) } }).Write(asset);
                await ExpectAsync<InvalidDataException>(Run, "无效的发布文件");
            }
            (external with { Identity = new string('d', 40) }).Write(asset);
            await ExpectAsync<InvalidDataException>(Run, "安装包中的清单");
            Pack(directory, release with { Files = new(release.Files) { ["collectors/firefox/extension/worker.js"] = new string('0', 64) } });
            await ExpectAsync<InvalidDataException>(Run, "发布文件的 SHA-256");
            Pack(directory, release with { Identity = new string('d', 40) });
            await ExpectAsync<InvalidDataException>(Run, "describe 与发布清单不符");
            Check(future.Installers.Count == 0, "invalid packages never reach install");

            Pack(directory, release);
            await ExpectAsync<IOException>(Run, "退出码 23");
            Check(future.HostVerification is { ReleaseCertificate: true, CurrentLayout: false }, "update requires a release certificate");
            Check(future.Installers is [var installer] && Path.GetFileName(installer) == Path.GetFileName(executable),
                "update hands the future layout to its packaged host");
        }

        async Task FirstUpdate()
        {
            var root = Under("first production install");
            using var log = new StringWriter();
            var desktop = new DesktopServices(_ => new MemoryJobs(), _ => new FixtureInstallation(new MemoryJobs(), log));
            var extractedHost = Path.GetDirectoryName(Store.HostExecutableIn(Under("update-release-5.0.1/host")))!;
            var cli = Commands.Create(desktop, log, extractedHost, root);
            var config = new InvocationConfiguration { EnableDefaultExceptionHandler = false };
            string[] update = ["update", "5.0.1", "--from", assets];
            var missing = Under("explicit missing store");
            Check(await cli.Parse(["--store", missing, .. update]).InvokeAsync(config) != 0 && !Directory.Exists(root) && !Directory.Exists(missing),
                "an explicit missing store is refused and never bootstraps production");
            Check(await cli.Parse(update).InvokeAsync(config) == 0, "update from an unpacked host succeeds");
            var instance = Instance.Open(root);
            var extension = ChromeExtension.DirectoryFor(instance);
            Check(instance.Name == "prod" && ReleaseManifest.Read(instance.Store.Manifest).Version == "5.0.1" &&
                log.ToString().Contains($"Load unpacked Chrome extension: {extension}") &&
                log.ToString().Contains($"Expected Chrome extension ID: {ChromeExtension.Id(extension)}"),
                "first update creates prod and prints the installed extension path and ID");

            var nested = Commands.Create(desktop, log, Path.GetDirectoryName(dev.Store.HostExecutable), root);
            await ExpectAsync<ArgumentException>(() => nested.Parse(update).InvokeAsync(config), "prod");
        }

        static string DatabaseHash(string path)
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return Convert.ToHexString(SHA256.HashData(file));
        }

        string? Snapshot(string version, string source, string id)
        {
            var path = new Store(Path.Combine(store.Backups, version)).LatestSegments("facts", source, id).Single().Path;
            Check(File.Exists(path), $"missing backup {path}");
            using var connection = Open(path);
            Check(Sql(connection, "PRAGMA journal_mode") is "delete", "a backup is a standalone database");
            return Sql(connection, "SELECT group_concat(scope, ',') FROM (SELECT scope FROM _progress ORDER BY rowid)") as string;
        }

        static SqliteConnection Open(string path)
        {
            var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            connection.Open();
            return connection;
        }

        static object? Sql(SqliteConnection connection, string sql)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            return command.ExecuteScalar();
        }
    }
}
