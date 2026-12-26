namespace Orisumi.Core;

/// Replaces a file with another in one step, also while other processes have it open for reading
/// (with FileShare.Delete): readers keep the old content, later opens see the new one.
public static partial class AtomicFile
{
    // Windows also needs deletion sharing when a reader overlaps a rename or removal.
    public static StreamReader OpenText(string path) =>
        new(path, new FileStreamOptions { Share = FileShare.Read | FileShare.Delete });

    public static partial void Replace(string source, string destination);
}
