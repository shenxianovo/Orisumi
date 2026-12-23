using Orisumi.Core;

namespace Orisumi.Desktop;

// Prepare the login registration before touching it so a partially applied change can be undone.
internal interface ILoginRegistration
{
    Task Apply(CancellationToken token);
    Task Restore(CancellationToken token);
}

internal interface IVizInstallation : ILoginRegistration
{
    string Site { get; }
    void Prepare(string staged);
}

internal interface IDesktopInstallation
{
    IVizInstallation? Viz => null;
    void CleanRetired() { }
    // launchd starts every collector through the host app, so replacing the app means registering them again.
    bool CollectorsStartFromHost => false;
    string HostExecutable(string directory);
    CommandProcess RunHost { get; }
    Task VerifyHost(string directory, bool requireReleaseCertificate, CancellationToken token);
    Task ExtractPackage(string archive, string directory, CancellationToken token);
    Action ActivateDirectory(string staged, string destination);
    Task<ILoginRegistration> PrepareLogin(CancellationToken token);
    void LinkCommand();
}
