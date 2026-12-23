namespace Orisumi.Core;

public sealed partial class Store
{
    public static partial void SetReadOnly(string path, bool readOnly) =>
        File.SetUnixFileMode(path, readOnly ? UnixFileMode.UserRead : UnixFileMode.UserRead | UnixFileMode.UserWrite);

    public static partial void CreateDatabaseFile(string path)
    {
        using var file = File.Open(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });
    }
}
