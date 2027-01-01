using System.Text;
using CloudInit.DataSources;
using CloudInit.Modules;
using CloudInit.Net;
using CloudInit.Os;
using CloudInit.UserData;

namespace CloudInit.Engine;

public enum Stage { Local, Network, Config, Final }

public sealed class StageOutcome
{
    public Stage Stage { get; init; }
    public List<string> Errors { get; } = new();
    public bool Disabled { get; set; }
    public bool RebootRequested { get; set; }
    public string? RebootReason { get; set; }
    public PowerRequest? Power { get; set; }
    public InstanceData? Instance { get; set; }
    public bool Ok => Errors.Count == 0;
}

/// <summary>Runs the cloud-init boot stages: local, network, config and final.</summary>
public sealed class CloudInitEngine
{
    public const int MaxRebootsPerInstance = 3;

    public CloudPaths Paths { get; }
    readonly ILog _log;
    readonly IOperatingSystem _os;
    readonly ICommandRunner _runner;
    readonly IHttp _http;

    public IReadOnlyList<IDataSource> DataSources { get; set; } = DataSourceRegistry.All();
    public IReadOnlyList<IModule> Modules { get; set; } = ModuleRegistry.All();
    public Func<IEnumerable<VolumeInfo>> Volumes { get; set; } = DataSourceContext.DefaultVolumes;
    public Func<DmiInfo>? Dmi { get; set; }
    public Func<string, bool> FileExists { get; set; } = File.Exists;
    /// <summary>Extra sink for script output, on top of cloud-init-output.log.</summary>
    public Action<string>? Console { get; set; }

    public CloudInitEngine(CloudPaths paths, ILog log, IOperatingSystem os, ICommandRunner runner, IHttp http)
    {
        Paths = paths;
        _log = log;
        _os = os;
        _runner = runner;
        _http = http;
    }

    // ---- configuration ----

    /// <summary>Built-in defaults, then cloud.cfg, then cloud.cfg.d/*.cfg in name order.</summary>
    public Map LoadSystemConfig()
    {
        var cfg = ModuleRegistry.DefaultConfig();
        var files = new List<string> { Paths.ConfigFile };
        if (Directory.Exists(Paths.ConfigDir))
            files.AddRange(Directory.GetFiles(Paths.ConfigDir, "*.cfg").OrderBy(f => f, StringComparer.Ordinal));
        foreach (var f in files.Where(File.Exists))
        {
            try { cfg = ConfigMerger.MergeDefault(cfg, YamlUtil.LoadMap(File.ReadAllText(f))); }
            catch (Exception e) when (e is YamlDotNet.Core.YamlException or FormatException or IOException)
            {
                _log.Error($"cannot load {f}: {e.Message}");
            }
        }
        return cfg;
    }

    void Output(string text)
    {
        try
        {
            Directory.CreateDirectory(Paths.LogDir);
            File.AppendAllText(Paths.OutputLogFile, text.EndsWith('\n') ? text : text + "\n");
        }
        catch (IOException) { /* output log is best effort */ }
        Console?.Invoke(text);
    }

    // ---- datasource ----

    InstanceData? Find(Map sys, bool localOnly)
    {
        var ctx = new DataSourceContext
        {
            Http = _http, Runner = _runner, Log = _log, Paths = Paths,
            Config = sys.GetDict("datasource") ?? new Map(),
            Volumes = Volumes,
            Dmi = new Lazy<DmiInfo>(() => Dmi != null ? Dmi() : DmiInfo.Query(_runner)),
            FileExists = FileExists,
        };
        var order = Cfg.StrList(sys.Get("datasource_list"));
        var wait = TimeSpan.FromSeconds(Cfg.Int(sys.GetDict("system_info").Get("max_wait")) ?? 120);
        return DataSourceRegistry.Find(DataSources, order, ctx, localOnly, wait);
    }

    public InstanceData? LoadCache()
    {
        if (!File.Exists(Paths.InstanceCacheFile)) return null;
        try { return InstanceData.FromJson(File.ReadAllText(Paths.InstanceCacheFile)); }
        catch (Exception e) when (e is System.Text.Json.JsonException or FormatException or IOException)
        {
            _log.Warn("instance cache is unreadable, ignoring it: " + e.Message);
            return null;
        }
    }

    void SaveCache(InstanceData data)
    {
        Directory.CreateDirectory(Paths.DataDir);
        File.WriteAllText(Paths.InstanceCacheFile, data.ToJson());
    }

    void ApplyNetwork(InstanceData data, Map sys, StageOutcome outcome)
    {
        NetworkState state;
        try
        {
            if (sys.GetDict("network") is { } fromSys) state = NetworkConfig.Parse(fromSys);
            else if (data.NetworkConfig == null) return;
            else state = data.NetworkFormat == "openstack" ? NetworkConfig.ParseOpenStack(data.NetworkConfig) : NetworkConfig.Parse(data.NetworkConfig);
        }
        catch (FormatException e) { outcome.Errors.Add("network config is invalid: " + e.Message); _log.Error(outcome.Errors[^1]); return; }
        foreach (var w in state.Warnings) _log.Warn(w);
        if (state.Disabled || state.Interfaces.Count == 0) return;

        var sem = Path.Combine(Paths.InstanceSemDir(data.InstanceId), "apply_network");
        if (File.Exists(sem)) { _log.Debug("network config already applied for this instance"); return; }
        Directory.CreateDirectory(Path.GetDirectoryName(sem)!);
        try
        {
            _os.ApplyNetwork(state);
            File.WriteAllText(sem, DateTime.UtcNow.ToString("o"));
            _log.Info($"applied network config to {state.Interfaces.Count} interface(s)");
        }
        catch (OsException e) { outcome.Errors.Add(e.Message); _log.Error(e.Message); }
    }

    // ---- stages ----

    public StageOutcome RunStage(Stage stage)
    {
        var outcome = new StageOutcome { Stage = stage };
        Paths.EnsureBaseDirs();
        if (File.Exists(Paths.DisabledFile))
        {
            _log.Info($"cloud-init is disabled by {Paths.DisabledFile}");
            outcome.Disabled = true;
            return outcome;
        }
        SecureRoot();
        var status = StatusStore.Load(Paths);
        if (stage == Stage.Local) status = new StatusStore(Paths);
        status.Begin(stage);
        try
        {
            switch (stage)
            {
                case Stage.Local: RunLocal(outcome); break;
                case Stage.Network: RunNetwork(outcome); break;
                default: RunLater(stage, outcome); break;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or InvalidOperationException
                                      or System.Text.Json.JsonException or YamlDotNet.Core.YamlException or OsException)
        {
            outcome.Errors.Add($"{stage} stage failed: {e.Message}");
            _log.Error(outcome.Errors[^1]);
        }
        status.End(stage, outcome.Errors, outcome.Instance?.DataSource);
        if (stage == Stage.Final)
            File.WriteAllText(Paths.ResultFile, JsonUtil.Serialize(new Map
            {
                ["v1"] = new Map
                {
                    ["datasource"] = outcome.Instance?.DataSource,
                    ["errors"] = status.AllErrors().Cast<object?>().ToList(),
                },
            }));
        return outcome;
    }

    /// <summary>User-data, the merged config and logs can hold secrets, so only administrators may read the root.</summary>
    void SecureRoot()
    {
        if (File.Exists(Paths.SecuredMarker)) return;
        try
        {
            _os.RestrictToAdmins(Paths.Root);
            File.WriteAllText(Paths.SecuredMarker, DateTime.UtcNow.ToString("o"));
        }
        catch (OsException e) { _log.Warn($"could not restrict access to {Paths.Root}: {e.Message}"); }
    }

    void RunLocal(StageOutcome outcome)
    {
        if (File.Exists(Paths.InstanceCacheFile)) File.Delete(Paths.InstanceCacheFile);
        var sys = LoadSystemConfig();
        var data = Find(sys, localOnly: true);
        if (data == null) { _log.Info("no local datasource found"); return; }
        outcome.Instance = data;
        SaveCache(data);
        ApplyNetwork(data, sys, outcome);
    }

    void RunNetwork(StageOutcome outcome)
    {
        var sys = LoadSystemConfig();
        var data = LoadCache();
        if (data == null)
        {
            data = Find(sys, localOnly: false);
            if (data == null)
            {
                if (!Cfg.StrList(sys.Get("datasource_list")).Any(n => n.Equals("None", StringComparison.OrdinalIgnoreCase)))
                {
                    outcome.Errors.Add("no datasource found");
                    _log.Error("no datasource found");
                    return;
                }
                _log.Info("no datasource found, continuing with system configuration only");
                data = new InstanceData();
            }
            SaveCache(data);
            ApplyNetwork(data, sys, outcome);
        }
        outcome.Instance = data;

        var previous = File.Exists(Paths.InstanceIdFile) ? File.ReadAllText(Paths.InstanceIdFile).Trim() : null;
        if (previous != data.InstanceId)
        {
            if (previous != null) File.WriteAllText(Paths.PreviousInstanceIdFile, previous);
            File.WriteAllText(Paths.InstanceIdFile, data.InstanceId);
            _log.Info($"new instance {data.InstanceId}" + (previous == null ? "" : $" (previously {previous})"));
        }
        Directory.CreateDirectory(Paths.InstanceDir(data.InstanceId));
        File.WriteAllText(Paths.InstanceDataFile, JsonUtil.Serialize(data.ToInstanceDataView(true)));

        var jinja = data.ToInstanceDataView(true);
        var user = new UserDataProcessor(_http, _log, jinja).Process(data.UserData);
        var vendorOn = (user.CloudConfig.GetDict("vendor_data") ?? sys.GetDict("vendor_data")).GetBool("enabled", true);
        var vendor = vendorOn ? new UserDataProcessor(_http, _log, jinja).Process(data.VendorData) : new ProcessedData();
        var cfg = ConfigMerger.MergeDefault(ConfigMerger.MergeDefault(sys, vendor.CloudConfig), user.CloudConfig);
        NormalizeBinary(cfg);
        File.WriteAllText(Paths.InstanceCloudConfig(data.InstanceId), JsonUtil.Serialize(cfg));

        WriteScripts(Paths.InstanceVendorScriptsDir(data.InstanceId), vendor.Scripts, clean: true);
        WriteScripts(Paths.InstanceScriptsDir(data.InstanceId), user.Scripts.Where(s => s.Frequency == ScriptFrequency.PerInstance), clean: true);
        // Only this directory belongs to the datasource. Leave local per-boot drop-ins alone.
        var perBoot = Paths.InstancePerBootScriptsDir(data.InstanceId);
        if (Directory.Exists(perBoot))
            foreach (var old in Directory.GetFiles(perBoot)) File.Delete(old);
        WriteScripts(perBoot, user.Scripts.Where(s => s.Frequency == ScriptFrequency.PerBoot), clean: false);
        WriteScripts(Paths.PerOnceScripts, user.Scripts.Where(s => s.Frequency == ScriptFrequency.PerOnce), clean: false);

        var ctx = NewContext(cfg, data);
        var hooks = Paths.InstanceBootHooksDir(data.InstanceId);
        WriteScripts(hooks, vendor.BootHooks.Concat(user.BootHooks), clean: true);
        try { ScriptRunner.RunDirectory(ctx, hooks); }
        catch (ModuleException e) { outcome.Errors.Add("boothook: " + e.Message); _log.Error(outcome.Errors[^1]); }

        RunModules("cloud_init_modules", ctx, outcome);
    }

    void RunLater(Stage stage, StageOutcome outcome)
    {
        var data = LoadCache();
        if (data == null || !File.Exists(Paths.InstanceCloudConfig(data.InstanceId)))
        {
            outcome.Errors.Add("the init stage has not run for this boot; run `cloud-init init` first");
            _log.Error(outcome.Errors[^1]);
            return;
        }
        outcome.Instance = data;
        var cfg = JsonUtil.Parse(File.ReadAllText(Paths.InstanceCloudConfig(data.InstanceId))) as Map ?? new Map();
        var ctx = NewContext(cfg, data);
        RunModules(stage == Stage.Config ? "cloud_config_modules" : "cloud_final_modules", ctx, outcome);
    }

    ModuleContext NewContext(Map cfg, InstanceData data) => new()
    {
        Config = cfg, Instance = data, Os = _os, Runner = _runner, Http = _http, Log = _log, Paths = Paths, Output = Output,
    };

    /// <summary>The merged config is stored as JSON, so binary write_files content is turned into base64 text.</summary>
    static void NormalizeBinary(Map cfg)
    {
        foreach (var item in cfg.GetList("write_files") ?? new List<object?>())
        {
            if (item is not Map f || f.Get("content") is not byte[] bytes) continue;
            var enc = (f.GetStr("encoding") ?? "").ToLowerInvariant();
            if (enc is "gz" or "gzip") { f["content"] = Convert.ToBase64String(bytes); f["encoding"] = "gz+b64"; }
            else if (enc.Length == 0 || enc.StartsWith("text", StringComparison.Ordinal)) { f["content"] = Convert.ToBase64String(bytes); f["encoding"] = "b64"; }
            else f["content"] = Encoding.UTF8.GetString(bytes);
        }
    }

    static void WriteScripts(string dir, IEnumerable<ScriptPart> scripts, bool clean)
    {
        var list = scripts.ToList();
        if (clean && Directory.Exists(dir))
            foreach (var old in Directory.GetFiles(dir, "part-*")) File.Delete(old);
        if (list.Count == 0) return;
        Directory.CreateDirectory(dir);
        foreach (var s in list) File.WriteAllBytes(Path.Combine(dir, s.FileName), s.Content);
    }

    // ---- modules ----

    public static Frequency? ParseFrequency(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "always" or "per-boot" or "per-always" or "boot" => Frequency.PerBoot,
        "once" or "per-once" => Frequency.PerOnce,
        "once-per-instance" or "per-instance" or "instance" => Frequency.PerInstance,
        _ => null,
    };

    void RunModules(string listKey, ModuleContext ctx, StageOutcome outcome)
    {
        foreach (var entry in ctx.Config.GetList(listKey) ?? new List<object?>())
        {
            var (rawName, freq) = entry switch
            {
                List<object?> pair when pair.Count > 0 => (Cfg.Str(pair[0]), pair.Count > 1 ? ParseFrequency(Cfg.Str(pair[1])) : null),
                _ => (Cfg.Str(entry), (Frequency?)null),
            };
            if (rawName == null) continue;
            var name = ModuleRegistry.Normalize(rawName);
            if (ModuleRegistry.Aliases.TryGetValue(name, out var alias))
            {
                if (alias == null) continue;
                name = alias;
            }
            var module = Modules.FirstOrDefault(m => m.Name == name);
            if (module == null) { _log.Debug($"module {rawName} is not available on Windows, skipping"); continue; }
            RunModule(module, freq ?? module.Frequency, ctx, outcome, force: false);
        }
        outcome.RebootRequested = ctx.RebootRequested;
        outcome.RebootReason = ctx.RebootReason;
        outcome.Power = ctx.Power;
    }

    void RunModule(IModule module, Frequency freq, ModuleContext ctx, StageOutcome outcome, bool force)
    {
        if (!force && module.ConfigKeys.Count > 0 && !module.ConfigKeys.Any(ctx.Config.ContainsKey))
        {
            _log.Debug($"module {module.Name}: no applicable config, skipping");
            return;
        }
        var sem = freq switch
        {
            Frequency.PerInstance => Path.Combine(Paths.InstanceSemDir(ctx.InstanceId), "config_" + module.Name),
            Frequency.PerOnce => Path.Combine(Paths.OnceSemDir, "config_" + module.Name + ".once"),
            _ => null,
        };
        if (sem != null && !force)
        {
            if (File.Exists(sem)) { _log.Debug($"module {module.Name}: already ran ({freq}), skipping"); return; }
            Directory.CreateDirectory(Path.GetDirectoryName(sem)!);
            File.WriteAllText(sem, DateTime.UtcNow.ToString("o"));
        }
        _log.Debug($"module {module.Name}: running");
        try { module.Run(ctx); }
        catch (Exception e)
        {
            // A module must never take the whole boot down; record the failure and carry on.
            var msg = $"module {module.Name} failed: {e.Message}";
            outcome.Errors.Add(msg);
            _log.Error(msg);
        }
    }

    /// <summary>Runs one module by name against the current instance, ignoring its semaphore.</summary>
    public StageOutcome RunSingle(string name)
    {
        var outcome = new StageOutcome { Stage = Stage.Config };
        var data = LoadCache();
        if (data == null || !File.Exists(Paths.InstanceCloudConfig(data.InstanceId)))
        {
            outcome.Errors.Add("no instance data; run `cloud-init init` first");
            return outcome;
        }
        var module = Modules.FirstOrDefault(m => m.Name == ModuleRegistry.Normalize(name));
        if (module == null) { outcome.Errors.Add($"unknown module '{name}'"); return outcome; }
        var cfg = JsonUtil.Parse(File.ReadAllText(Paths.InstanceCloudConfig(data.InstanceId))) as Map ?? new Map();
        var ctx = NewContext(cfg, data);
        RunModule(module, Frequency.PerBoot, ctx, outcome, force: true);
        outcome.Instance = data;
        outcome.RebootRequested = ctx.RebootRequested;
        outcome.RebootReason = ctx.RebootReason;
        outcome.Power = ctx.Power;
        return outcome;
    }

    // ---- whole boot ----

    /// <summary>
    /// Runs all four stages, as the Windows service does. If a module needs a reboot the machine restarts
    /// after the current stage and the remaining work resumes on the next boot.
    /// </summary>
    public List<StageOutcome> RunAll()
    {
        var outcomes = new List<StageOutcome>();
        foreach (var stage in new[] { Stage.Local, Stage.Network, Stage.Config, Stage.Final })
        {
            var o = RunStage(stage);
            outcomes.Add(o);
            if (o.Disabled) return outcomes;
            if (o.Power != null)
            {
                TryPower(o.Power);
                return outcomes;
            }
            if (o.RebootRequested && TryReboot(o)) return outcomes;
        }
        return outcomes;
    }

    /// <summary>Reboots if allowed. Returns false when the reboot was refused and the boot should carry on.</summary>
    public bool TryReboot(StageOutcome o)
    {
        var id = o.Instance?.InstanceId ?? "";
        var allow = true;
        if (o.Instance != null && File.Exists(Paths.InstanceCloudConfig(id)) &&
            JsonUtil.Parse(File.ReadAllText(Paths.InstanceCloudConfig(id))) is Map cfg)
            allow = cfg.GetDict("system_info").GetBool("allow_reboot", true);
        if (!allow) { _log.Warn($"a reboot is required ({o.RebootReason}) but system_info.allow_reboot is false"); return false; }

        // Guard against reboot loops: count the reboots this agent started for this instance.
        var count = 0;
        if (File.Exists(Paths.RebootCountFile))
        {
            var parts = File.ReadAllText(Paths.RebootCountFile).Trim().Split('|');
            if (parts.Length == 2 && parts[0] == id) int.TryParse(parts[1], out count);
        }
        if (count >= MaxRebootsPerInstance)
        {
            _log.Error($"a reboot is required ({o.RebootReason}) but {count} reboots were already made for this instance; not rebooting again");
            return false;
        }
        File.WriteAllText(Paths.RebootCountFile, $"{id}|{count + 1}");
        _log.Info($"rebooting: {o.RebootReason}");
        return TryShutdown(PowerAction.Reboot, 5, "cloud-init: " + o.RebootReason);
    }

    /// <summary>Carries out a power_state request.</summary>
    public bool TryPower(PowerRequest p)
    {
        _log.Info($"power_state: {p.Action} in {p.DelaySeconds}s");
        return TryShutdown(p.Action, p.DelaySeconds, p.Message ?? "cloud-init power_state");
    }

    bool TryShutdown(PowerAction action, int delay, string message)
    {
        try { _os.Shutdown(action, delay, message); return true; }
        catch (OsException e) { _log.Error("shutdown failed: " + e.Message); return false; }
    }

    // ---- maintenance ----

    /// <summary>Removes per-instance state so the next boot is treated as a first boot.</summary>
    public void Clean(bool logs, bool seed)
    {
        foreach (var d in new[] { Paths.InstancesDir, Paths.DataDir, Paths.OnceSemDir })
            if (Directory.Exists(d)) Directory.Delete(d, true);
        if (logs && Directory.Exists(Paths.LogDir)) Directory.Delete(Paths.LogDir, true);
        if (seed && Directory.Exists(Paths.SeedDir)) Directory.Delete(Paths.SeedDir, true);
    }
}

/// <summary>status.json: when each stage started and finished, and what went wrong.</summary>
public sealed class StatusStore
{
    readonly CloudPaths _paths;
    Map _data = new() { ["stages"] = new Map() };

    public StatusStore(CloudPaths paths) => _paths = paths;

    public static StatusStore Load(CloudPaths paths)
    {
        var s = new StatusStore(paths);
        if (!File.Exists(paths.StatusFile)) return s;
        try
        {
            if (JsonUtil.Parse(File.ReadAllText(paths.StatusFile)) is Map m && m.GetDict("stages") != null) s._data = m;
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or IOException or UnauthorizedAccessException) { /* start fresh */ }
        return s;
    }

    Map Stages => _data.GetDict("stages")!;
    static string Key(Stage s) => s.ToString().ToLowerInvariant();

    public void Begin(Stage stage)
    {
        Stages[Key(stage)] = new Map { ["start"] = DateTime.UtcNow.ToString("o"), ["finished"] = null, ["errors"] = new List<object?>() };
        Save();
    }

    public void End(Stage stage, IEnumerable<string> errors, string? dataSource)
    {
        var s = Stages.GetDict(Key(stage)) ?? new Map();
        s["finished"] = DateTime.UtcNow.ToString("o");
        s["errors"] = errors.Cast<object?>().ToList();
        Stages[Key(stage)] = s;
        if (dataSource != null) _data["datasource"] = dataSource;
        Save();
    }

    void Save()
    {
        Directory.CreateDirectory(_paths.DataDir);
        File.WriteAllText(_paths.StatusFile, JsonUtil.Serialize(_data));
    }

    public List<string> AllErrors() =>
        Stages.Values.OfType<Map>().SelectMany(s => Cfg.StrList(s.Get("errors"))).ToList();

    public string? DataSource => _data.GetStr("datasource");
    public Map Raw => _data;

    /// <summary>One of: disabled, not started, running, done, error.</summary>
    public string Summary()
    {
        if (File.Exists(_paths.DisabledFile)) return "disabled";
        if (Stages.Count == 0) return "not started";
        if (Stages.Values.OfType<Map>().Any(s => s.Get("finished") == null)) return "running";
        if (!Stages.ContainsKey(Key(Stage.Final))) return "running";
        return AllErrors().Count > 0 ? "error" : "done";
    }
}
