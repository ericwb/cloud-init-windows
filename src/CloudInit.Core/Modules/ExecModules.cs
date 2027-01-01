using System.Text;
using CloudInit.Os;

namespace CloudInit.Modules;

/// <summary>bootcmd: runs early on every boot.</summary>
public sealed class BootCmdModule : ModuleBase
{
    public override string Name => "bootcmd";
    public override Frequency Frequency => Frequency.PerBoot;
    public override IReadOnlyList<string> ConfigKeys => new[] { "bootcmd" };

    public override void Run(ModuleContext ctx)
    {
        var items = ctx.Config.GetList("bootcmd");
        if (items == null || items.Count == 0) return;
        var (content, ext) = ShellScript.Build(items, ctx.Shell);
        var dir = ctx.Paths.InstanceDir(ctx.InstanceId);
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "bootcmd" + ext);
        File.WriteAllText(file, content, new UTF8Encoding(false));
        try
        {
            var code = ScriptRunner.RunFile(ctx, file);
            if (code is not (0 or null)) throw new ModuleException($"bootcmd exited with {code}");
        }
        finally { File.Delete(file); }
    }
}

/// <summary>runcmd: writes the commands to a script that scripts_user runs in the final stage.</summary>
public sealed class RunCmdModule : ModuleBase
{
    public override string Name => "runcmd";
    public override IReadOnlyList<string> ConfigKeys => new[] { "runcmd" };

    public override void Run(ModuleContext ctx)
    {
        var items = ctx.Config.GetList("runcmd");
        if (items == null) return;
        var (content, ext) = ShellScript.Build(items, ctx.Shell);
        var dir = ctx.Paths.InstanceScriptsDir(ctx.InstanceId);
        Directory.CreateDirectory(dir);
        foreach (var old in Directory.GetFiles(dir, "runcmd.*")) File.Delete(old);
        File.WriteAllText(Path.Combine(dir, "runcmd" + ext), content, new UTF8Encoding(false));
    }
}

public sealed class ScriptsModule : ModuleBase
{
    readonly Func<ModuleContext, string>[] _dirs;
    public ScriptsModule(string name, Frequency frequency, params Func<ModuleContext, string>[] dirs)
    {
        Name = name;
        Frequency = frequency;
        _dirs = dirs;
    }
    public override string Name { get; }
    public override Frequency Frequency { get; }
    public override void Run(ModuleContext ctx) => ScriptRunner.RunDirectory(ctx, _dirs.Select(dir => dir(ctx)).ToArray());
}

/// <summary>packages, package_update, package_upgrade through Chocolatey or winget.</summary>
public sealed class PackagesModule : ModuleBase
{
    public override string Name => "package_update_upgrade_install";
    public override IReadOnlyList<string> ConfigKeys => new[] { "packages", "package_update", "package_upgrade", "package_reboot_if_required" };

    public override void Run(ModuleContext ctx)
    {
        var cfg = ctx.Config;
        var byManager = new Dictionary<string, List<(string Name, string? Version)>>();
        void Add(string? manager, object? entry)
        {
            var (name, version) = entry switch
            {
                List<object?> pair when pair.Count > 0 => (Cfg.Str(pair[0]), pair.Count > 1 ? Cfg.Str(pair[1]) : null),
                _ => (Cfg.Str(entry), null),
            };
            if (string.IsNullOrWhiteSpace(name)) return;
            var key = manager ?? "";
            if (!byManager.TryGetValue(key, out var list)) byManager[key] = list = new();
            list.Add((name, version));
        }
        foreach (var p in cfg.GetList("packages") ?? new List<object?>())
        {
            if (p is Map m)
                foreach (var kv in m)
                    foreach (var e in Cfg.List(kv.Value) ?? new List<object?> { kv.Value }) Add(kv.Key.ToLowerInvariant(), e);
            else Add(null, p);
        }

        var update = cfg.GetBool("package_update", false) || cfg.GetBool("apt_update", false);
        var upgrade = cfg.GetBool("package_upgrade", false) || cfg.GetBool("apt_upgrade", false);
        var errors = new List<string>();

        string? Default()
        {
            var pref = (ctx.SystemInfo.GetStr("package_manager") ?? "auto").ToLowerInvariant();
            if (pref is "choco" or "chocolatey" or "winget") return pref == "winget" ? "winget" : "choco";
            // Chocolatey first: winget is a per-user app and often unavailable to the SYSTEM account.
            if (ctx.Os.CommandExists("choco")) return "choco";
            if (ctx.Os.CommandExists("winget")) return "winget";
            return null;
        }

        void Exec(string file, params string[] args)
        {
            ctx.Log.Info($"packages: {file} {string.Join(' ', args)}");
            var r = ctx.Runner.Run(file, args);
            if (r.StdOut.Length > 0) ctx.Output(r.StdOut);
            if (r.StdErr.Length > 0) ctx.Output(r.StdErr);
            // 3010 is "success, reboot required" for Windows installers.
            if (r.ExitCode == 3010) { ctx.RequestReboot("package installation asked for a reboot"); return; }
            if (!r.Ok) errors.Add($"{file} {args.FirstOrDefault()} {args.Skip(1).FirstOrDefault()} exited with {r.ExitCode}");
        }

        var needDefault = update || upgrade || byManager.ContainsKey("");
        var dflt = needDefault ? Default() : null;
        if (needDefault && dflt == null)
            throw new ModuleException("no package manager found; install Chocolatey or winget in the image, or set system_info.package_manager");

        if (dflt == "winget" && update) Exec("winget", "source", "update", "--disable-interactivity");
        if (upgrade)
        {
            if (dflt == "choco") Exec("choco", "upgrade", "all", "-y", "--no-progress");
            else Exec("winget", "upgrade", "--all", "--silent", "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity");
        }

        foreach (var (key, pkgs) in byManager)
        {
            var manager = key.Length == 0 ? dflt! : key is "chocolatey" ? "choco" : key;
            foreach (var (name, version) in pkgs)
            {
                switch (manager)
                {
                    case "choco":
                        var c = new List<string> { "install", name, "-y", "--no-progress" };
                        if (version != null) { c.Add("--version"); c.Add(version); }
                        Exec("choco", c.ToArray());
                        break;
                    case "winget":
                        var w = new List<string> { "install", "--id", name, "--exact", "--silent", "--scope", "machine", "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity" };
                        if (version != null) { w.Add("--version"); w.Add(version); }
                        Exec("winget", w.ToArray());
                        break;
                    default:
                        ctx.Log.Warn($"packages: package manager '{manager}' is not available on Windows, skipping {name}");
                        break;
                }
            }
        }

        if (cfg.GetBool("package_reboot_if_required", false) && ctx.Os.IsRebootPending())
            ctx.RequestReboot("a reboot is pending after package installation");
        if (errors.Count > 0) throw new ModuleException(string.Join("; ", errors));
    }
}

public sealed class PhoneHomeModule : ModuleBase
{
    public override string Name => "phone_home";
    public override IReadOnlyList<string> ConfigKeys => new[] { "phone_home" };
    static readonly string[] AllKeys = { "pub_key_rsa", "pub_key_ecdsa", "pub_key_ed25519", "instance_id", "hostname", "fqdn" };

    public override void Run(ModuleContext ctx)
    {
        var ph = ctx.Config.GetDict("phone_home") ?? new Map();
        var url = ph.GetStr("url");
        if (string.IsNullOrWhiteSpace(url)) { ctx.Log.Warn("phone_home: no url, skipping"); return; }
        url = url.Replace("$INSTANCE_ID", Uri.EscapeDataString(ctx.InstanceId));
        var post = ph.Get("post");
        var wanted = post is null || Cfg.Str(post) == "all" ? AllKeys.ToList() : Cfg.StrList(post);
        var (host, domain) = HostnameModule.Resolve(ctx.Config, ctx.Instance);
        host ??= ctx.Os.GetHostname();
        var values = new Dictionary<string, string?>
        {
            ["instance_id"] = ctx.InstanceId, ["hostname"] = host, ["fqdn"] = domain == null ? host : $"{host}.{domain}",
        };
        foreach (var type in new[] { "rsa", "ecdsa", "ed25519" })
        {
            var pub = Path.Combine(ctx.Os.SshConfigDir, $"ssh_host_{type}_key.pub");
            values["pub_key_" + type] = File.Exists(pub) ? File.ReadAllText(pub).Trim() : null;
        }
        var body = string.Join("&", wanted.Where(k => values.GetValueOrDefault(k) != null)
            .Select(k => $"{Uri.EscapeDataString(k)}={Uri.EscapeDataString(values[k]!)}"));
        var tries = (int)(Cfg.Int(ph.Get("tries")) ?? 10);
        var headers = new Dictionary<string, string> { ["Content-Type"] = "application/x-www-form-urlencoded" };
        for (var i = 1; i <= Math.Max(tries, 1); i++)
        {
            var r = ctx.Http.Send("POST", url, headers, Encoding.UTF8.GetBytes(body), TimeSpan.FromSeconds(30));
            if (r.Ok) { ctx.Log.Info($"phone_home: posted to {url}"); return; }
            ctx.Log.Debug($"phone_home: attempt {i} failed ({(r.Status == 0 ? r.Error : "HTTP " + r.Status)})");
            if (i < tries) Thread.Sleep(TimeSpan.FromSeconds(Math.Min(i, 5)));
        }
        throw new ModuleException($"could not reach {url} after {tries} attempt(s)");
    }
}

public sealed class FinalMessageModule : ModuleBase
{
    public const string Default = "Cloud-init v. $version finished at $timestamp. Datasource $datasource. Up $uptime seconds";
    public override string Name => "final_message";
    public override Frequency Frequency => Frequency.PerBoot;

    public override void Run(ModuleContext ctx)
    {
        var msg = (ctx.Config.GetStr("final_message") ?? Default)
            .Replace("$version", CloudInitVersion.Value).Replace("$VERSION", CloudInitVersion.Value)
            .Replace("$timestamp", DateTime.UtcNow.ToString("R")).Replace("$TIMESTAMP", DateTime.UtcNow.ToString("R"))
            .Replace("$datasource", ctx.Instance.DataSource).Replace("$DATASOURCE", ctx.Instance.DataSource)
            .Replace("$uptime", (Environment.TickCount64 / 1000).ToString()).Replace("$UPTIME", (Environment.TickCount64 / 1000).ToString());
        ctx.Output(msg + "\n");
        ctx.Log.Info(msg);
    }
}

/// <summary>power_state: asks the engine to shut down or reboot once the final stage has finished.</summary>
public sealed class PowerStateModule : ModuleBase
{
    public override string Name => "power_state_change";
    public override IReadOnlyList<string> ConfigKeys => new[] { "power_state" };

    public override void Run(ModuleContext ctx)
    {
        var ps = ctx.Config.GetDict("power_state") ?? new Map();
        var mode = (ps.GetStr("mode") ?? "").ToLowerInvariant();
        if (mode is not ("poweroff" or "halt" or "reboot")) throw new ModuleException($"power_state: unknown mode '{mode}'");

        var condition = ps.Get("condition");
        if (condition is false) return;
        if (condition is string or List<object?>)
        {
            var r = condition is List<object?> argv
                ? ctx.Runner.Run(Cfg.Str(argv[0]) ?? "", argv.Skip(1).Select(a => Cfg.Str(a) ?? ""))
                : ctx.Runner.Run("cmd.exe", new[] { "/d", "/c", (string)condition });
            if (!r.Ok) { ctx.Log.Info($"power_state: condition exited with {r.ExitCode}, not changing power state"); return; }
        }

        var delay = 0;
        var d = (Cfg.Str(ps.Get("delay")) ?? "now").Trim();
        if (d != "now")
        {
            if (!int.TryParse(d.TrimStart('+'), out var minutes)) throw new ModuleException($"power_state: cannot parse delay '{d}'");
            delay = minutes * 60;
        }
        ctx.Power = new PowerRequest(mode == "reboot" ? PowerAction.Reboot : PowerAction.PowerOff, delay, ps.GetStr("message"));
    }
}

/// <summary>Warns about cloud-config keys that only make sense on Linux, so they are not silently dropped.</summary>
public sealed class UnsupportedKeysModule : ModuleBase
{
    public override string Name => "unsupported";
    public override Frequency Frequency => Frequency.PerInstance;

    public static readonly string[] Keys =
    {
        "apt", "apt_pipelining", "apt_mirror", "apt_sources", "apk_repos", "yum_repos", "yum_repo_dir", "zypper", "snap", "snappy",
        "ubuntu_advantage", "ubuntu_pro", "landscape", "lxd", "byobu_by_default", "fan", "grub_dpkg", "grub-dpkg", "rsyslog",
        "random_seed", "seed_random", "rh_subscription", "spacewalk", "mcollective", "puppet", "chef", "salt_minion", "ansible",
        "wireguard", "drivers", "ubuntu_drivers", "autoinstall", "bootc", "device_aliases", "emit_upstart", "resize_rootfs",
        "disable_root", "disable_root_opts", "no_ssh_fingerprints", "ssh_fp_console_blacklist", "ssh_key_console_blacklist",
        "ssh_publish_hostkeys", "ssh_quiet_keygen", "ssh_svcname", "ssh_genkeytypes_legacy", "manage_etc_hosts_legacy",
        "mount_default_fields", "disable_ec2_metadata", "create_hostname_file", "prefer_fqdn_over_hostname", "debconf_selections",
        "apt_update", "apt_upgrade", "apt_reboot_if_required", "locale_configfile", "updates", "reporting", "rancher", "debug",
    };

    /// <summary>Keys that are accepted and deliberately do nothing on Windows.</summary>
    public static readonly string[] Harmless =
    {
        "resize_rootfs", "disable_root", "disable_root_opts", "prefer_fqdn_over_hostname", "create_hostname_file", "mount_default_fields",
        "apt_update", "apt_upgrade", "ssh_quiet_keygen", "ssh_svcname", "no_ssh_fingerprints", "debug", "reporting", "updates",
        "locale_configfile", "ssh_publish_hostkeys", "ssh_fp_console_blacklist", "ssh_key_console_blacklist", "device_aliases",
    };

    public override void Run(ModuleContext ctx)
    {
        var found = Keys.Where(k => ctx.Config.ContainsKey(k) && !Harmless.Contains(k)).ToList();
        if (found.Count > 0)
            ctx.Log.Warn("these cloud-config keys are not supported on Windows and were ignored: " + string.Join(", ", found));
    }
}

public static class CloudInitVersion
{
    public const string Value = "0.1.0";
}
