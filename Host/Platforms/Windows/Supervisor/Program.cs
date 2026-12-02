using Orisumi.Core;
using Orisumi.Supervisor;

if (args is not ["--store", var root]) return 2;
SupervisorLog? log = null;
try
{
    var store = new Store(root);
    if (!Directory.Exists(store.Root)) throw new DirectoryNotFoundException(store.Root);
    log = new SupervisorLog(store.Logs);
    AppDomain.CurrentDomain.UnhandledException += (_, crash) =>
        log.Error($"exiting: unhandled exception{Environment.NewLine}{crash.ExceptionObject}");
    log.Info("starting");
    WindowsSupervisor.Run(Instance.Open(root).Store, log);
    return 0;
}
catch (Exception error)
{
    if (log is null) Console.Error.WriteLine(error);
    else log.Error($"exiting with code 1: {error}");
    return 1;
}
