namespace CloudInit.Modules;

public static class ModuleRegistry
{
    public static IReadOnlyList<IModule> All() => new IModule[]
    {
        new BootCmdModule(), new WriteFilesModule(false), new WriteFilesModule(true), new GrowpartModule(), new DiskSetupModule(),
        new MountsModule(), new HostnameModule(false), new HostnameModule(true), new UpdateEtcHostsModule(), new ResolvConfModule(),
        new CaCertsModule(), new UsersGroupsModule(), new SshModule(), new SetPasswordsModule(), new LocaleModule(),
        new KeyboardModule(), new TimezoneModule(), new NtpModule(), new RunCmdModule(), new UnsupportedKeysModule(),
        new PackagesModule(),
        new ScriptsModule("scripts_vendor", Frequency.PerInstance, c => c.Paths.InstanceVendorScriptsDir(c.InstanceId)),
        new ScriptsModule("scripts_per_once", Frequency.PerOnce, c => c.Paths.PerOnceScripts),
        new ScriptsModule("scripts_per_boot", Frequency.PerBoot, c => c.Paths.PerBootScripts,
            c => c.Paths.InstancePerBootScriptsDir(c.InstanceId)),
        new ScriptsModule("scripts_per_instance", Frequency.PerInstance, c => c.Paths.PerInstanceScripts),
        new ScriptsModule("scripts_user", Frequency.PerInstance, c => c.Paths.InstanceScriptsDir(c.InstanceId)),
        new KeysToConsoleModule(), new PhoneHomeModule(), new FinalMessageModule(), new PowerStateModule(),
    };

    /// <summary>Upstream module names that are folded into another module here.</summary>
    public static readonly Dictionary<string, string?> Aliases = new()
    {
        ["resizefs"] = null, ["ssh_authkey_fingerprints"] = null, ["users_groups"] = "users_groups",
        ["ssh_import_id"] = null, ["install_hotplug"] = null, ["migrator"] = null, ["seed_random"] = null,
    };

    public static string Normalize(string name) => name.Trim().Replace('-', '_').ToLowerInvariant();

    public static Map DefaultConfig() => new()
    {
        ["datasource_list"] = DataSources.DataSourceRegistry.DefaultOrder.Cast<object?>().ToList(),
        ["system_info"] = new Map
        {
            ["default_user"] = new Map
            {
                ["name"] = "Admin", ["gecos"] = "cloud-init default user",
                ["groups"] = new List<object?> { "Administrators" },
            },
            ["shell"] = "cmd",
            ["package_manager"] = "auto",
            ["allow_reboot"] = true,
            ["max_wait"] = 120L,
        },
        ["cloud_init_modules"] = Names("bootcmd", "write_files", "growpart", "disk_setup", "mounts", "set_hostname", "update_hostname",
            "update_etc_hosts", "resolv_conf", "ca_certs", "users_groups", "ssh"),
        ["cloud_config_modules"] = Names("set_passwords", "locale", "keyboard", "timezone", "ntp", "runcmd", "unsupported"),
        ["cloud_final_modules"] = Names("package_update_upgrade_install", "write_files_deferred", "scripts_vendor", "scripts_per_once",
            "scripts_per_boot", "scripts_per_instance", "scripts_user", "keys_to_console", "phone_home", "final_message", "power_state_change"),
    };

    static List<object?> Names(params string[] names) => names.Cast<object?>().ToList();
}

public sealed record SchemaIssue(bool IsError, string Message);

/// <summary>A light check of a cloud-config document: unknown keys, Linux-only keys and wrong value types.</summary>
public static class SchemaChecker
{
    static readonly Dictionary<string, string> Types = new()
    {
        ["bootcmd"] = "list", ["runcmd"] = "list", ["write_files"] = "list", ["packages"] = "list", ["mounts"] = "list",
        ["fs_setup"] = "list", ["disk_setup"] = "map", ["growpart"] = "map", ["swap"] = "map", ["ntp"] = "map|null",
        ["chpasswd"] = "map", ["ssh_keys"] = "map", ["ssh"] = "map", ["keyboard"] = "map", ["phone_home"] = "map",
        ["power_state"] = "map", ["resolv_conf"] = "map", ["ca_certs"] = "map", ["ca-certs"] = "map", ["system_info"] = "map",
        ["hostname"] = "str", ["fqdn"] = "str", ["timezone"] = "str", ["password"] = "str", ["final_message"] = "str",
        ["locale"] = "str|bool", ["preserve_hostname"] = "bool", ["manage_resolv_conf"] = "bool", ["package_update"] = "bool",
        ["package_upgrade"] = "bool", ["package_reboot_if_required"] = "bool", ["ssh_deletekeys"] = "bool",
        ["allow_public_ssh_keys"] = "bool", ["ssh_pwauth"] = "bool|str", ["manage_etc_hosts"] = "bool|str",
        ["ssh_authorized_keys"] = "list", ["ssh_import_id"] = "list", ["ssh_genkeytypes"] = "list", ["users"] = "list|map|str", ["groups"] = "list|map|str",
        ["user"] = "map|str", ["datasource_list"] = "list", ["datasource"] = "map", ["network"] = "map",
        ["cloud_init_modules"] = "list", ["cloud_config_modules"] = "list", ["cloud_final_modules"] = "list",
        ["merge_how"] = "str|list", ["merge_type"] = "str|list", ["vendor_data"] = "map", ["output"] = "map",
    };

    public static IReadOnlyCollection<string> KnownKeys => Types.Keys;

    static string Kind(object? v) => v switch
    {
        null => "null", Map => "map", List<object?> => "list", bool => "bool", string or byte[] => "str", _ => "number",
    };

    public static List<SchemaIssue> Check(Map cfg)
    {
        var issues = new List<SchemaIssue>();
        foreach (var kv in cfg)
        {
            if (Types.TryGetValue(kv.Key, out var expected))
            {
                var kind = Kind(kv.Value);
                var ok = expected.Split('|').Contains(kind) || (kind == "number" && expected.Contains("str"));
                if (!ok) issues.Add(new SchemaIssue(true, $"{kv.Key}: expected {expected.Replace("|", " or ")}, got {kind}"));
            }
            else if (UnsupportedKeysModule.Harmless.Contains(kv.Key))
                issues.Add(new SchemaIssue(false, $"{kv.Key}: accepted but has no effect on Windows"));
            else if (UnsupportedKeysModule.Keys.Contains(kv.Key))
                issues.Add(new SchemaIssue(false, $"{kv.Key}: not supported on Windows, will be ignored"));
            else issues.Add(new SchemaIssue(true, $"{kv.Key}: unknown key"));
        }
        foreach (var item in cfg.GetList("write_files") ?? new List<object?>())
            if (item is not Map f || !f.Has("path")) issues.Add(new SchemaIssue(true, "write_files: every entry needs a path"));
        foreach (var item in cfg.GetList("runcmd") ?? new List<object?>())
            if (item is Map) issues.Add(new SchemaIssue(true, "runcmd: entries must be strings or lists of strings"));
        foreach (var u in cfg.GetList("users") ?? new List<object?>())
            if (u is Map um && (um.Has("passwd") || um.Has("hashed_passwd")))
                issues.Add(new SchemaIssue(false, $"users: hashed password for {um.GetStr("name")} cannot be applied on Windows; use plain_text_passwd"));
        if (cfg.GetStr("hostname") is { Length: > 15 } h && !h.Contains('.'))
            issues.Add(new SchemaIssue(false, $"hostname: '{h}' exceeds 15 characters and will be truncated"));
        return issues;
    }
}
