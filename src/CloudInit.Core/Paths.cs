using System.Text.RegularExpressions;

namespace CloudInit;

/// <summary>On-disk layout, the Windows counterpart of /etc/cloud and /var/lib/cloud.</summary>
public sealed class CloudPaths
{
    public string Root { get; }

    public CloudPaths(string? root = null) => Root = Path.GetFullPath(root ?? DefaultRoot());

    public static string DefaultRoot()
    {
        var env = Environment.GetEnvironmentVariable("CLOUD_INIT_ROOT");
        if (!string.IsNullOrEmpty(env)) return env;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "cloud-init");
    }

    public string ConfigFile => Path.Combine(Root, "cloud.cfg");
    public string ConfigDir => Path.Combine(Root, "cloud.cfg.d");
    public string SecuredMarker => Path.Combine(Root, ".secured");
    public string DisabledFile => Path.Combine(Root, "cloud-init.disabled");
    public string DataDir => Path.Combine(Root, "data");
    public string LogDir => Path.Combine(Root, "log");
    public string LogFile => Path.Combine(LogDir, "cloud-init.log");
    public string OutputLogFile => Path.Combine(LogDir, "cloud-init-output.log");
    public string SeedDir => Path.Combine(Root, "seed");
    public string ScriptsDir => Path.Combine(Root, "scripts");
    public string PerBootScripts => Path.Combine(ScriptsDir, "per-boot");
    public string PerInstanceScripts => Path.Combine(ScriptsDir, "per-instance");
    public string PerOnceScripts => Path.Combine(ScriptsDir, "per-once");
    public string InstancesDir => Path.Combine(Root, "instances");
    public string OnceSemDir => Path.Combine(Root, "sem");
    public string InstanceIdFile => Path.Combine(DataDir, "instance-id");
    public string PreviousInstanceIdFile => Path.Combine(DataDir, "previous-instance-id");
    public string InstanceCacheFile => Path.Combine(DataDir, "instance.json");
    public string InstanceDataFile => Path.Combine(DataDir, "instance-data.json");
    public string StatusFile => Path.Combine(DataDir, "status.json");
    public string ResultFile => Path.Combine(DataDir, "result.json");
    public string RebootCountFile => Path.Combine(DataDir, "reboot-count");

    public string InstanceDir(string instanceId) =>
        Path.Combine(InstancesDir, Regex.Replace(instanceId, @"[^A-Za-z0-9._-]", "_"));
    public string InstanceSemDir(string id) => Path.Combine(InstanceDir(id), "sem");
    public string InstanceScriptsDir(string id) => Path.Combine(InstanceDir(id), "scripts");
    public string InstanceVendorScriptsDir(string id) => Path.Combine(InstanceDir(id), "scripts", "vendor");
    public string InstancePerBootScriptsDir(string id) => Path.Combine(InstanceDir(id), "per-boot");
    public string InstanceBootHooksDir(string id) => Path.Combine(InstanceDir(id), "boothooks");
    public string InstanceCloudConfig(string id) => Path.Combine(InstanceDir(id), "cloud-config.json");

    public void EnsureBaseDirs()
    {
        foreach (var d in new[] { Root, ConfigDir, DataDir, LogDir, SeedDir, PerBootScripts, PerInstanceScripts, PerOnceScripts, InstancesDir, OnceSemDir })
            Directory.CreateDirectory(d);
    }
}
