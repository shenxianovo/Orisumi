using System.Text.Json;
using Orisumi.Capture.Storage;
using Orisumi.Core;

namespace Orisumi.Dev;

internal static partial class MigrateV8Command
{
    private static void Apply(string plan, string directory, string targetDirectory, bool all)
    {
        var staging = new Store(directory);
        var target = new Store(targetDirectory);
        Require(target.Root != staging.Root, "Staging directory must be separate from target");
        Require(all || Directory.Exists(target.Root), $"Missing target store: {target.Root}");
        var products = Products(plan, staging, LoadPlan(plan));
        using var sessionLock = Store.WaitLock(target.LockFile("sync.session"));
        var locks = new List<FileStream>();
        try
        {
            // Hold the writer gates through preflight and installation, including pointer replacement.
            foreach (var prefix in products.Select(p => $"{p.Item.Key.Category}.{p.Item.Key.Source}").Distinct().Order())
            {
                locks.Add(Store.WaitLock(target.LockFile(prefix + ".writer")));
                locks.Add(Store.WaitLock(target.LockFile(prefix)));
            }
            var installs = new List<Action>();
            foreach (var (item, product) in products)
            {
                var (category, source, stream, number) = item.Key;
                var existing = target.Segments(category, source, stream).ToArray();
                if (!all && existing.Length == 0) continue;
                var old = existing.Where(s => s.File.SegmentNo == number).ToArray();
                var path = item.Output(target);
                var staged = item.Output(staging);
                using var stagedDb = DatabaseSnapshot.OpenStandalone(staged);
                Require(Inspect(stagedDb, item.Key, item.NewRevision) == item.After, $"Unexpected output: {staged}");
                if (old.Length > 0)
                {
                    var (localPath, file) = old[^1];
                    var local = InspectInput(localPath, item.Key, file.Revision);
                    Require(file.Month == item.Month && item.Before.Host == local.Host && local.CreatedAt == item.Before.CreatedAt,
                        $"Target identity mismatch: {localPath}");
                    var decision = SegmentReplacement.Compare(local.Version(file.Revision), item.After.Version(item.NewRevision),
                        () => SegmentReplacement.Digest(localPath), () => product.Sha256);
                    Require(decision.Action != ReplacementAction.Refuse, $"Target conflict ({decision.Reason}): {localPath}");
                    if (file.Revision == item.NewRevision)
                    {
                        Require(local == item.After && SegmentReplacement.Digest(localPath) == product.Sha256,
                            $"Conflicting target revision: {localPath}");
                    }
                    else
                    {
                        if (file.Revision == item.Revision && local.SealedAt != null)
                            Require(SegmentReplacement.Digest(localPath) == product.SealedInputSha256,
                                $"Conflicting sealed input: {localPath}");
                        // A higher migration revision must never hide new writes made after planning.
                        Require(local.SeqMax.GetValueOrDefault() <= item.Before.SeqMax.GetValueOrDefault() &&
                            local.WriteVersion <= item.Before.WriteVersion &&
                            (local.SealedAt == null || local.SealedAt == item.Before.SealedAt) &&
                            (file.Revision < item.Revision || local.WriteVersion < item.Before.WriteVersion ||
                                local with { SchemaHash = item.Before.SchemaHash } == item.Before),
                            $"Target advanced since planning: {localPath}");
                    }
                }
                else if (existing.Length > 0)
                {
                    var last = existing[^1];
                    Require(InspectInput(last.Path, item.Key with { SegmentNo = last.File.SegmentNo }, last.File.Revision).Host == item.Before.Host,
                        $"Unexpected stream owner: {path}");
                }
                Require(!File.Exists(path + "-wal") && !File.Exists(path + "-shm") && !File.Exists(path + "-journal"),
                    $"Target revision has sidecars: {path}");
                var pointerPath = target.SegmentPointerFile(category, source);
                var pointer = Store.ReadSegmentPointer(pointerPath);
                var update = item.Before.SealedAt == null && pointer?.StreamId == stream &&
                    SegmentFileName.Parse(pointer.FileName)?.SegmentNo == number && pointer.FileName != Path.GetFileName(path);
                var superseded = old.Where(s => s.File.Revision < item.NewRevision).ToArray();
                if (File.Exists(path) && !update && superseded.Length == 0) continue;
                installs.Add(() =>
                {
                    if (!File.Exists(path)) Install(staged, path, product.Sha256, item.Before.SealedAt != null);
                    if (update)
                    {
                        var next = pointer! with { FileName = Path.GetFileName(path), BaseBytes = new FileInfo(path).Length };
                        Publish(pointerPath, JsonSerializer.SerializeToUtf8Bytes(next, StoreJson.Default.SegmentPointer));
                    }
                    foreach (var (previous, file) in superseded)
                        Archive(previous, target.SupersededSegmentFile(category, source, stream, file));
                });
            }
            foreach (var install in installs) install();
            Console.WriteLine($"Installed {installs.Count} segments");
        }
        finally
        {
            foreach (var gate in locks) gate.Dispose();
        }
    }

    private static void Install(string staged, string destination, string sha256, bool sealedFile)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temp = destination + "." + Guid.NewGuid().ToString("N");
        Store.CreateDatabaseFile(temp);
        try
        {
            using (var input = File.OpenRead(staged))
            using (var output = File.OpenWrite(temp))
            {
                input.CopyTo(output);
                output.Flush(flushToDisk: true);
            }
            Require(SegmentReplacement.Digest(temp) == sha256, $"Copy mismatch: {destination}");
            Store.SetReadOnly(temp, sealedFile);
            File.Move(temp, destination);
        }
        finally
        {
            if (File.Exists(temp))
            {
                Store.SetReadOnly(temp, false);
                File.Delete(temp);
            }
        }
    }

    private static void Archive(string path, string archive)
    {
        string[] suffixes = ["-wal", "-shm", ""];
        if (suffixes.Any(s => File.Exists(archive + s))) archive += "." + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(Path.GetDirectoryName(archive)!);
        var moved = new Stack<string>();
        try
        {
            foreach (var suffix in suffixes)
            {
                if (suffix != "" && !File.Exists(path + suffix)) continue;
                File.Move(path + suffix, archive + suffix);
                moved.Push(suffix);
            }
        }
        catch
        {
            foreach (var suffix in moved) File.Move(archive + suffix, path + suffix);
            throw;
        }
    }
}
