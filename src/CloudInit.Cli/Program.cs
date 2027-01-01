using System.IO.Compression;
using CloudInit.Engine;
using CloudInit.Modules;
using CloudInit.Os;
using CloudInit.Util;
using Map = System.Collections.Generic.Dictionary<string, object?>;

namespace CloudInit.Cli;

public static class Program
{
    public const string ServiceName = "cloud-init";

    public static int Main(string[] args) => Run(args, Console.Out, Console.Error);

    const string Usage = """
        usage: cloud-init [--root DIR] [--debug] <command> [options]

        commands:
          init [--local]                 run the local or network stage (datasource, user-data, early modules)
          modules --mode MODE            run the modules of a stage: init, config or final
          run                            run every stage in order (what the Windows service does)
          single --name MODULE           run one module now, ignoring its run-once marker
          status [--wait] [--long] [--format json]
          query [--all] [KEY]            show instance data, e.g. `query v1.instance_id`
          schema --config-file FILE      check a cloud-config file; --system checks the merged config
          clean [--logs] [--seed] [--reboot]
          collect-logs [--output FILE]   zip the logs and status files
          service install|uninstall|run  manage or host the Windows service
          version
        """;

    public static int Run(string[] argv, TextWriter stdout, TextWriter stderr, Func<CloudPaths, ILog, CloudInitEngine>? engineFactory = null)
    {
        var args = new List<string>(argv);
        string? root = null;
        var debug = false;
        while (args.Count > 0 && args[0].StartsWith('-'))
        {
            var a = args[0];
            args.RemoveAt(0);
            switch (a)
            {
                case "--root" when args.Count > 0: root = args[0]; args.RemoveAt(0); break;
                case "--debug" or "-d": debug = true; break;
                case "--version" or "-v": stdout.WriteLine("cloud-init for Windows " + CloudInitVersion.Value); return 0;
                case "--help" or "-h": stdout.WriteLine(Usage); return 0;
                default: stderr.WriteLine($"unknown option {a}\n{Usage}"); return 1;
            }
        }
        if (args.Count == 0) { stderr.WriteLine(Usage); return 1; }
        var command = args[0];
        args.RemoveAt(0);

        bool Flag(string name) => args.Remove(name);
        string? Option(params string[] names)
        {
            foreach (var n in names)
            {
                var i = args.IndexOf(n);
                if (i >= 0 && i + 1 < args.Count) { var v = args[i + 1]; args.RemoveRange(i, 2); return v; }
                var pre = args.FirstOrDefault(x => x.StartsWith(n + "=", StringComparison.Ordinal));
                if (pre != null) { args.Remove(pre); return pre[(n.Length + 1)..]; }
            }
            return null;
        }

        var paths = new CloudPaths(root);
        switch (command)
        {
            case "version":
                stdout.WriteLine("cloud-init for Windows " + CloudInitVersion.Value);
                return 0;
            case "help":
                stdout.WriteLine(Usage);
                return 0;
            case "status":
                return Status(paths, stdout, Flag("--wait") || Flag("-w"), Flag("--long") || Flag("-l"), Option("--format"));
            case "query":
                return Query(paths, stdout, stderr, Flag("--all") || Flag("-a"), args.FirstOrDefault());
            case "schema":
                return Schema(paths, stdout, stderr, Option("--config-file", "-c"), Flag("--system"));
            case "collect-logs":
                return CollectLogs(paths, stdout, Option("--output", "--tarfile", "-t") ?? "cloud-init-logs.zip");
        }

        using var logger = new Logger(SafeLogPath(paths)) { Verbose = debug };
        var runner = new ProcessCommandRunner();
        var os = new WindowsOs(runner, logger);
        using var http = new DefaultHttp();
        var engine = engineFactory?.Invoke(paths, logger) ?? new CloudInitEngine(paths, logger, os, runner, http);
        engine.Console ??= text => stdout.Write(text.EndsWith('\n') ? text : text + "\n");

        switch (command)
        {
            case "init":
                return Report(engine.RunStage(Flag("--local") ? Stage.Local : Stage.Network), engine, stderr);
            case "modules":
                var mode = (Option("--mode", "-m") ?? "config").ToLowerInvariant();
                var stage = mode switch { "init" => Stage.Network, "config" => Stage.Config, "final" => Stage.Final, _ => (Stage?)null };
                if (stage == null) { stderr.WriteLine($"unknown mode '{mode}' (use init, config or final)"); return 1; }
                return Report(engine.RunStage(stage.Value), engine, stderr);
            case "single":
                var name = Option("--name", "-n");
                if (name == null) { stderr.WriteLine("single: --name MODULE is required"); return 1; }
                return Report(engine.RunSingle(name), engine, stderr);
            case "run":
                return engine.RunAll().All(o => o.Ok) ? 0 : 1;
            case "clean":
                var reboot = Flag("--reboot") || Flag("-r");
                logger.Dispose(); // Windows cannot delete the log directory while the log is open
                engine.Clean(Flag("--logs") || Flag("-l"), Flag("--seed") || Flag("-s"));
                stdout.WriteLine("cloud-init state removed; the next boot runs as a first boot");
                if (reboot) os.Shutdown(PowerAction.Reboot, 5, "cloud-init clean --reboot");
                return 0;
            case "service":
                return Service(args.FirstOrDefault() ?? "", paths, engine, os, runner, logger, stdout, stderr);
            default:
                stderr.WriteLine($"unknown command '{command}'\n{Usage}");
                return 1;
        }
    }

    static string? SafeLogPath(CloudPaths paths)
    {
        try { Directory.CreateDirectory(paths.LogDir); return paths.LogFile; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    static int Report(StageOutcome o, CloudInitEngine engine, TextWriter stderr)
    {
        foreach (var e in o.Errors) stderr.WriteLine("error: " + e);
        if (o.Power != null)
        {
            return engine.TryPower(o.Power) && o.Ok ? 0 : 1;
        }
        if (o.RebootRequested)
            stderr.WriteLine($"a reboot is required: {o.RebootReason}. Reboot, then continue with the next stage.");
        return o.Ok ? 0 : 1;
    }

    static int Status(CloudPaths paths, TextWriter stdout, bool wait, bool isLong, string? format)
    {
        var status = StatusStore.Load(paths);
        while (wait && status.Summary() is "running" or "not started")
        {
            Thread.Sleep(1000);
            status = StatusStore.Load(paths);
        }
        var summary = status.Summary();
        var errors = status.AllErrors();
        if (format == "json")
        {
            stdout.WriteLine(JsonUtil.Serialize(new Map
            {
                ["status"] = summary, ["datasource"] = status.DataSource,
                ["errors"] = errors.Cast<object?>().ToList(), ["stages"] = status.Raw.Get("stages"),
            }));
        }
        else
        {
            stdout.WriteLine("status: " + summary);
            if (isLong)
            {
                stdout.WriteLine("datasource: " + (status.DataSource ?? "none"));
                foreach (var kv in status.Raw.GetDict("stages") ?? new Map())
                    if (kv.Value is Map s) stdout.WriteLine($"  {kv.Key}: started {s.GetStr("start")}, finished {s.GetStr("finished") ?? "-"}");
                foreach (var e in errors) stdout.WriteLine("error: " + e);
            }
        }
        return summary == "error" ? 1 : 0;
    }

    static int Query(CloudPaths paths, TextWriter stdout, TextWriter stderr, bool all, string? key)
    {
        if (!File.Exists(paths.InstanceDataFile)) { stderr.WriteLine("no instance data yet; cloud-init has not run"); return 1; }
        object? data;
        try { data = JsonUtil.Parse(File.ReadAllText(paths.InstanceDataFile)); }
        catch (UnauthorizedAccessException) { stderr.WriteLine("instance data is readable by administrators only"); return 1; }
        if (!all && key != null)
        {
            foreach (var seg in key.Split('.'))
            {
                if (data is Map m && (m.TryGetValue(seg, out var next) || m.TryGetValue(seg.Replace('_', '-'), out next))) data = next;
                else { stderr.WriteLine($"undefined instance-data key '{key}'"); return 1; }
            }
        }
        stdout.WriteLine(data is Map or List<object?> ? JsonUtil.Serialize(data) : Cfg.Str(data) ?? "");
        return 0;
    }

    static int Schema(CloudPaths paths, TextWriter stdout, TextWriter stderr, string? file, bool system)
    {
        Map cfg;
        try
        {
            if (file != null)
            {
                var text = File.ReadAllText(file);
                if (!text.TrimStart().StartsWith("#cloud-config", StringComparison.Ordinal))
                    stdout.WriteLine("warning: file does not start with '#cloud-config'");
                cfg = YamlUtil.LoadMap(text);
            }
            else if (system)
            {
                var id = File.Exists(paths.InstanceIdFile) ? File.ReadAllText(paths.InstanceIdFile).Trim() : null;
                if (id == null || !File.Exists(paths.InstanceCloudConfig(id))) { stderr.WriteLine("no merged config yet; cloud-init has not run"); return 1; }
                cfg = JsonUtil.Parse(File.ReadAllText(paths.InstanceCloudConfig(id))) as Map ?? new Map();
            }
            else { stderr.WriteLine("schema: pass --config-file FILE or --system"); return 1; }
        }
        catch (Exception e) when (e is IOException or FormatException or YamlDotNet.Core.YamlException or UnauthorizedAccessException)
        {
            stderr.WriteLine("invalid cloud-config: " + e.Message);
            return 1;
        }
        var issues = SchemaChecker.Check(cfg);
        foreach (var i in issues) stdout.WriteLine($"{(i.IsError ? "error" : "warning")}: {i.Message}");
        var errors = issues.Count(i => i.IsError);
        stdout.WriteLine(errors == 0 ? "Valid cloud-config" : $"Invalid cloud-config: {errors} error(s)");
        return errors == 0 ? 0 : 1;
    }

    static int CollectLogs(CloudPaths paths, TextWriter stdout, string output)
    {
        if (File.Exists(output)) File.Delete(output);
        using (var zip = ZipFile.Open(output, ZipArchiveMode.Create))
        {
            // instance.json and instance-data.json hold user-data and are left out on purpose.
            var files = new List<string> { paths.StatusFile, paths.ResultFile };
            if (Directory.Exists(paths.LogDir)) files.AddRange(Directory.GetFiles(paths.LogDir));
            foreach (var f in files.Where(File.Exists))
            {
                var entry = zip.CreateEntry(Path.GetRelativePath(paths.Root, f).Replace('\\', '/'));
                using var src = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var dst = entry.Open();
                src.CopyTo(dst);
            }
        }
        stdout.WriteLine("wrote " + Path.GetFullPath(output));
        return 0;
    }

    static int Service(string action, CloudPaths paths, CloudInitEngine engine, WindowsOs os, ICommandRunner runner,
        Logger logger, TextWriter stdout, TextWriter stderr)
    {
        if (!OperatingSystem.IsWindows()) { stderr.WriteLine("the service commands only work on Windows"); return 1; }
        switch (action)
        {
            case "run":
                logger.Console = false;
                engine.Console = null;
                CloudInitService.RunUnderScm(engine, os, logger);
                return 0;
            case "install":
                var exe = Environment.ProcessPath ?? throw new InvalidOperationException("cannot determine the executable path");
                var bin = $"\"{exe}\" --root \"{paths.Root}\" service run";
                var r = runner.Run("sc.exe", new[] { "create", ServiceName, "binPath=", bin, "start=", "auto", "obj=", "LocalSystem", "depend=", "Winmgmt", "DisplayName=", "cloud-init" });
                if (!r.Ok) { stderr.WriteLine("sc create failed: " + (r.StdOut + r.StdErr).Trim()); return 1; }
                runner.Run("sc.exe", new[] { "description", ServiceName, "Initialises this machine from cloud metadata and user-data on boot." });
                paths.EnsureBaseDirs();
                // User-data and generated passwords live under the root; keep ordinary users out.
                os.RestrictToAdmins(paths.Root);
                File.WriteAllText(paths.SecuredMarker, DateTime.UtcNow.ToString("o"));
                if (!File.Exists(paths.ConfigFile)) File.WriteAllText(paths.ConfigFile, DefaultCloudCfg);
                stdout.WriteLine($"service '{ServiceName}' installed; state and configuration live in {paths.Root}");
                return 0;
            case "uninstall":
                runner.Run("sc.exe", new[] { "stop", ServiceName });
                var d = runner.Run("sc.exe", new[] { "delete", ServiceName });
                if (!d.Ok) { stderr.WriteLine("sc delete failed: " + (d.StdOut + d.StdErr).Trim()); return 1; }
                stdout.WriteLine($"service '{ServiceName}' removed");
                return 0;
            default:
                stderr.WriteLine("usage: cloud-init service install|uninstall|run");
                return 1;
        }
    }

    public const string DefaultCloudCfg = """
        # cloud-init for Windows system configuration.
        # Anything here is the base that vendor-data and user-data are merged over.
        # Drop-in files in cloud.cfg.d\*.cfg are merged on top in name order.

        # datasource_list: [NoCloud, ConfigDrive, VMware, OpenStack, Azure, GCE, Ec2, None]

        # system_info:
        #   default_user:
        #     name: Admin
        #     groups: [Administrators]
        #   shell: cmd              # how runcmd/bootcmd strings run: cmd or powershell
        #   package_manager: auto   # auto, choco or winget
        #   allow_reboot: true      # reboot when a module needs it (for example a hostname change)
        #   max_wait: 120           # seconds to wait for a metadata service

        """;
}
