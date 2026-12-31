using System.Runtime.Versioning;
using System.ServiceProcess;
using CloudInit.Engine;
using CloudInit.Os;
using CloudInit.Util;

namespace CloudInit.Cli;

/// <summary>Hosts the engine as a Windows service: run every stage once per boot, then stop.</summary>
[SupportedOSPlatform("windows")]
public sealed class CloudInitService : ServiceBase
{
    readonly CloudInitEngine _engine;
    readonly IOperatingSystem _os;
    readonly ILog _log;

    CloudInitService(CloudInitEngine engine, IOperatingSystem os, ILog log)
    {
        _engine = engine;
        _os = os;
        _log = log;
        ServiceName = Program.ServiceName;
        CanStop = true;
    }

    public static void RunUnderScm(CloudInitEngine engine, IOperatingSystem os, ILog log) =>
        Run(new CloudInitService(engine, os, log));

    protected override void OnStart(string[] args)
    {
        var worker = new Thread(() =>
        {
            try
            {
                WaitForSetup();
                _engine.RunAll();
            }
            catch (Exception e)
            {
                // Last line of defence: an unhandled exception here would crash the service host.
                _log.Error("cloud-init service failed: " + e);
            }
            finally { Stop(); }
        }) { IsBackground = true, Name = "cloud-init" };
        worker.Start();
    }

    /// <summary>Renaming the computer or rebooting during sysprep specialize or OOBE breaks Windows Setup, so wait it out.</summary>
    void WaitForSetup()
    {
        var deadline = DateTime.UtcNow.AddMinutes(60);
        var announced = false;
        while (DateTime.UtcNow < deadline)
        {
            bool busy;
            try { busy = _os.IsSetupInProgress(); }
            catch (OsException e) { _log.Warn("cannot tell whether Windows Setup is running: " + e.Message); return; }
            if (!busy) return;
            if (!announced) { _log.Info("Windows Setup is in progress; waiting for it to finish"); announced = true; }
            Thread.Sleep(TimeSpan.FromSeconds(10));
        }
        _log.Warn("Windows Setup still reports in progress after 60 minutes; continuing anyway");
    }
}
