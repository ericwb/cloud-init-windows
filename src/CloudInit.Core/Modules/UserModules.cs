using System.Text;

namespace CloudInit.Modules;

/// <summary>The normalised view of the "users", "user" and "groups" config.</summary>
public sealed class UserSpec
{
    public required string Name { get; init; }
    public required Map Config { get; init; }
    public bool IsDefault { get; init; }
}

public static class UserConfig
{
    /// <summary>The default user's settings: system_info.default_user overlaid with the top-level "user" key.</summary>
    public static Map DefaultUser(Map cfg)
    {
        var d = (Map)Cfg.DeepCopy(cfg.GetDict("system_info").GetDict("default_user") ?? new Map())!;
        if (!d.Has("name")) d["name"] = "Admin";
        switch (cfg.Get("user"))
        {
            case string s: d["name"] = s; break;
            case Map m: foreach (var kv in m) d[kv.Key] = kv.Value; break;
        }
        return d;
    }

    public static List<UserSpec> Users(Map cfg)
    {
        var result = new List<UserSpec>();
        var users = cfg.Get("users");
        var items = users switch
        {
            null => new List<object?> { "default" },
            List<object?> l => l,
            string s => s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Cast<object?>().ToList(),
            Map m => m.Select(kv => (object?)Merge(new Map { ["name"] = kv.Key }, kv.Value as Map)).ToList(),
            _ => new List<object?>(),
        };
        foreach (var item in items)
        {
            switch (item)
            {
                case string s when s == "default":
                case Map dm when dm.GetStr("name") == "default":
                    var d = DefaultUser(cfg);
                    if (item is Map overrides) foreach (var kv in overrides) if (kv.Key != "name") d[kv.Key] = kv.Value;
                    result.Add(new UserSpec { Name = d.GetStr("name")!, Config = d, IsDefault = true });
                    break;
                case string s:
                    result.Add(new UserSpec { Name = s, Config = new Map { ["name"] = s } });
                    break;
                case Map m when m.GetStr("name") is { Length: > 0 } name:
                    result.Add(new UserSpec { Name = name, Config = m });
                    break;
            }
        }
        return result;
    }

    static Map Merge(Map a, Map? b)
    {
        if (b != null) foreach (var kv in b) a[kv.Key] = kv.Value;
        return a;
    }

    public static string? DefaultUserName(Map cfg) => Users(cfg).FirstOrDefault(u => u.IsDefault)?.Name;

    /// <summary>Group names from a comma-separated string, a list, or a map (keys are the names).</summary>
    public static List<string> GroupNames(object? value) => value switch
    {
        null => new List<string>(),
        string s => s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
        Map m => m.Keys.ToList(),
        _ => Cfg.StrList(value),
    };
}

public static class SshUtil
{
    /// <summary>
    /// Adds public keys for a user. Windows OpenSSH reads administrators' keys from
    /// %ProgramData%\ssh\administrators_authorized_keys and everyone else's from their profile.
    /// </summary>
    public static void AuthorizeKeys(ModuleContext ctx, string user, IEnumerable<string> keys)
    {
        var wanted = keys.Select(k => k.Trim()).Where(k => k.Length > 0).Distinct().ToList();
        if (wanted.Count == 0) return;
        string file;
        var admin = ctx.Os.IsAdministrator(user);
        if (admin)
        {
            Directory.CreateDirectory(ctx.Os.SshConfigDir);
            file = Path.Combine(ctx.Os.SshConfigDir, "administrators_authorized_keys");
        }
        else
        {
            var dir = Path.Combine(ctx.Os.EnsureUserProfile(user), ".ssh");
            Directory.CreateDirectory(dir);
            file = Path.Combine(dir, "authorized_keys");
        }
        var existing = File.Exists(file) ? File.ReadAllLines(file).Select(l => l.Trim()).ToList() : new List<string>();
        var added = wanted.Where(k => !existing.Contains(k)).ToList();
        if (added.Count > 0)
        {
            var text = string.Join("\n", existing.Where(l => l.Length > 0).Concat(added)) + "\n";
            File.WriteAllText(file, text, new UTF8Encoding(false));
        }
        if (admin) ctx.Os.RestrictToAdmins(file); else ctx.Os.RestrictToUser(file, user);
        ctx.Log.Info($"ssh: {added.Count} key(s) added for {user} in {file}");
    }

    /// <summary>Sets a global option in sshd_config, before the first Match block. Returns true if the file changed.</summary>
    public static bool SetSshdOption(ModuleContext ctx, string option, string value)
    {
        var path = Path.Combine(ctx.Os.SshConfigDir, "sshd_config");
        if (!File.Exists(path)) { ctx.Log.Warn($"ssh: {path} not found; is OpenSSH Server installed?"); return false; }
        var lines = File.ReadAllLines(path).ToList();
        var wanted = $"{option} {value}";
        var firstMatch = lines.FindIndex(l => l.TrimStart().StartsWith("Match ", StringComparison.OrdinalIgnoreCase));
        var limit = firstMatch < 0 ? lines.Count : firstMatch;
        var found = false;
        for (var i = 0; i < limit; i++)
        {
            var t = lines[i].TrimStart();
            var bare = t.TrimStart('#').TrimStart();
            if (!bare.StartsWith(option + " ", StringComparison.OrdinalIgnoreCase) && !bare.StartsWith(option + "\t", StringComparison.OrdinalIgnoreCase)) continue;
            if (found) { if (!t.StartsWith('#')) lines[i] = "#" + lines[i]; continue; }
            lines[i] = wanted;
            found = true;
        }
        if (!found) lines.Insert(limit, wanted);
        var before = File.ReadAllLines(path);
        if (before.SequenceEqual(lines)) return false;
        File.WriteAllLines(path, lines);
        return true;
    }

    public static List<string> ImportIds(ModuleContext ctx, IEnumerable<string> ids)
    {
        var keys = new List<string>();
        foreach (var id in ids)
        {
            var parts = id.Split(':', 2);
            var (provider, name) = parts.Length == 2 ? (parts[0].ToLowerInvariant(), parts[1]) : ("lp", parts[0]);
            var url = provider switch
            {
                "gh" => $"https://github.com/{Uri.EscapeDataString(name)}.keys",
                "lp" => $"https://launchpad.net/~{Uri.EscapeDataString(name)}/+sshkeys",
                _ => null,
            };
            if (url == null) { ctx.Log.Warn($"ssh_import_id: unknown provider in '{id}' (use gh: or lp:)"); continue; }
            var r = ctx.Http.GetWithRetry(url, timeout: TimeSpan.FromSeconds(30));
            if (!r.Ok) { ctx.Log.Warn($"ssh_import_id: cannot fetch keys for {id}: {(r.Status == 0 ? r.Error : "HTTP " + r.Status)}"); continue; }
            keys.AddRange(r.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }
        return keys;
    }
}

public sealed class UsersGroupsModule : ModuleBase
{
    public override string Name => "users_groups";
    static readonly string[] Ignored = { "shell", "homedir", "uid", "system", "no_create_home", "no_user_group", "no_log_init", "selinux_user", "snapuser", "ssh_redirect_user", "lock_passwd", "inactive", "doas" };

    public override void Run(ModuleContext ctx)
    {
        var os = ctx.Os;
        var groupMembers = new Dictionary<string, List<string>>();
        foreach (var g in ctx.Config.Get("groups") switch
                 {
                     List<object?> l => l,
                     null => new List<object?>(),
                     var other => new List<object?> { other },
                 })
        {
            switch (g)
            {
                case Map m:
                    foreach (var kv in m) groupMembers[kv.Key] = Cfg.StrList(kv.Value);
                    break;
                case not null:
                    foreach (var name in UserConfig.GroupNames(g)) groupMembers.TryAdd(name, new List<string>());
                    break;
            }
        }
        foreach (var name in groupMembers.Keys) EnsureGroup(ctx, name);

        var errors = new List<string>();
        foreach (var user in UserConfig.Users(ctx.Config))
        {
            try { ConfigureUser(ctx, user); }
            catch (Exception e) when (e is Os.OsException or IOException or ModuleException or UnauthorizedAccessException)
            {
                errors.Add($"user {user.Name}: {e.Message}");
            }
        }
        foreach (var (group, members) in groupMembers)
            foreach (var member in members)
            {
                if (os.UserExists(member)) os.AddUserToGroup(member, group);
                else ctx.Log.Warn($"groups: cannot add unknown user '{member}' to {group}");
            }
        if (errors.Count > 0) throw new ModuleException(string.Join("; ", errors));
    }

    static void EnsureGroup(ModuleContext ctx, string name)
    {
        if (ctx.Os.GroupExists(name)) return;
        ctx.Os.CreateGroup(name);
        ctx.Log.Info($"groups: created {name}");
    }

    static void ConfigureUser(ModuleContext ctx, UserSpec user)
    {
        var os = ctx.Os;
        var c = user.Config;
        var name = user.Name;
        if (name.Length > 20) throw new ModuleException("Windows user names are limited to 20 characters");
        foreach (var k in Ignored)
            if (c.Has(k)) ctx.Log.Debug($"users: '{k}' has no Windows equivalent, ignored for {name}");
        if (c.Has("passwd") || c.Has("hashed_passwd"))
            ctx.Log.Warn($"users: hashed passwords cannot be applied on Windows; use plain_text_passwd for {name}");

        var password = c.GetStr("plain_text_passwd") ?? (user.IsDefault ? ctx.Config.GetStr("password") : null);
        if (!os.UserExists(name))
        {
            // Windows accounts need a password; an unknown random one leaves SSH keys as the only way in.
            os.CreateUser(name, password ?? Passwords.Generate(), c.GetStr("gecos"), "Created by cloud-init");
            ctx.Log.Info($"users: created {name}");
        }
        else if (password != null) os.SetUserPassword(name, password);

        var groups = UserConfig.GroupNames(c.Get("groups"));
        if (c.GetStr("primary_group") is { } pg && !groups.Contains(pg)) groups.Add(pg);
        var sudo = c.Get("sudo");
        if (sudo is not (null or false) && !groups.Any(g => g.Equals("Administrators", StringComparison.OrdinalIgnoreCase)))
            groups.Add("Administrators");
        foreach (var g in groups)
        {
            if (c.GetBool("create_groups", true)) EnsureGroup(ctx, g);
            os.AddUserToGroup(name, g);
        }

        if (c.GetStr("expiredate") is { } exp)
        {
            if (DateTime.TryParse(exp, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var date))
                os.SetUserExpiry(name, date);
            else ctx.Log.Warn($"users: cannot parse expiredate '{exp}' for {name}");
        }
        if (Cfg.Bool(c.Get("enabled")) == false) os.SetUserEnabled(name, false);

        var keys = Cfg.StrList(c.Get("ssh_authorized_keys") ?? c.Get("ssh-authorized-keys"));
        var ids = Cfg.StrList(c.Get("ssh_import_id") ?? c.Get("ssh-import-id"));
        if (ids.Count > 0) keys.AddRange(SshUtil.ImportIds(ctx, ids));
        SshUtil.AuthorizeKeys(ctx, name, keys);
    }
}

public sealed class SetPasswordsModule : ModuleBase
{
    public override string Name => "set_passwords";
    public override IReadOnlyList<string> ConfigKeys => new[] { "chpasswd", "password", "ssh_pwauth" };

    public override void Run(ModuleContext ctx)
    {
        var os = ctx.Os;
        var chpasswd = ctx.Config.GetDict("chpasswd") ?? new Map();
        var expire = chpasswd.GetBool("expire", true);
        var changed = new List<string>();
        var random = new List<string>();

        void Set(string user, string? password, string? type)
        {
            type = (type ?? "text").ToLowerInvariant();
            if (type == "hash" || (password != null && password.StartsWith('$') && password.Count(ch => ch == '$') >= 3))
            {
                ctx.Log.Warn($"set_passwords: hashed passwords cannot be applied on Windows, skipping {user}");
                return;
            }
            if (type == "random" || password is "R" or "RANDOM")
            {
                password = Passwords.Generate();
                random.Add($"{user}:{password}");
            }
            if (password == null) return;
            if (!os.UserExists(user)) { ctx.Log.Warn($"set_passwords: user '{user}' does not exist"); return; }
            os.SetUserPassword(user, password);
            changed.Add(user);
        }

        if (ctx.Config.GetStr("password") is { } pw && UserConfig.DefaultUserName(ctx.Config) is { } def) Set(def, pw, "text");

        foreach (var u in chpasswd.GetList("users") ?? new List<object?>())
            if (u is Map um && um.GetStr("name") is { } n) Set(n, um.GetStr("password"), um.GetStr("type"));

        var list = chpasswd.Get("list") switch
        {
            string s => s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
            var other => Cfg.StrList(other),
        };
        foreach (var line in list)
        {
            var kv = line.Split(':', 2);
            if (kv.Length == 2) Set(kv[0].Trim(), kv[1], null);
        }

        if (random.Count > 0)
            ctx.Output("Set the following 'random' passwords\n" + string.Join("\n", random) + "\n");
        if (expire)
            foreach (var u in changed.Distinct()) os.ExpireUserPassword(u);

        var pwauth = ctx.Config.Get("ssh_pwauth");
        if (Cfg.Bool(pwauth) is { } allow)
        {
            if (SshUtil.SetSshdOption(ctx, "PasswordAuthentication", allow ? "yes" : "no") && os.ServiceExists("sshd"))
                os.RestartService("sshd");
        }
    }
}

public sealed class SshModule : ModuleBase
{
    public override string Name => "ssh";
    static readonly string[] KeyTypes = { "rsa", "ecdsa", "ed25519" };

    public override void Run(ModuleContext ctx)
    {
        var os = ctx.Os;
        var cfg = ctx.Config;
        if (cfg.GetDict("ssh").GetBool("install_server", false)) os.InstallOpenSshServer();
        var dir = os.SshConfigDir;
        var changed = false;

        if (Directory.Exists(dir))
        {
            if (cfg.GetBool("ssh_deletekeys", true))
                foreach (var f in Directory.GetFiles(dir, "ssh_host_*key*")) { File.Delete(f); changed = true; }

            if (cfg.GetDict("ssh_keys") is { } hostKeys)
            {
                foreach (var kv in hostKeys)
                {
                    var parts = kv.Key.Split('_', 2);
                    if (parts.Length != 2 || Cfg.Str(kv.Value) is not { } content) continue;
                    var suffix = parts[1] switch { "private" => "", "public" => ".pub", "certificate" => "-cert.pub", _ => null };
                    if (suffix == null) { ctx.Log.Warn($"ssh_keys: unknown entry '{kv.Key}'"); continue; }
                    var file = Path.Combine(dir, $"ssh_host_{parts[0]}_key{suffix}");
                    File.WriteAllText(file, content.TrimEnd() + "\n", new UTF8Encoding(false));
                    if (suffix.Length == 0) os.RestrictToAdmins(file);
                    changed = true;
                }
            }

            if (os.CommandExists("ssh-keygen"))
            {
                var types = cfg.Has("ssh_genkeytypes") ? Cfg.StrList(cfg.Get("ssh_genkeytypes")) : KeyTypes.ToList();
                foreach (var type in types)
                {
                    var file = Path.Combine(dir, $"ssh_host_{type}_key");
                    if (File.Exists(file)) continue;
                    var r = ctx.Runner.Run("ssh-keygen", new[] { "-q", "-t", type, "-N", "", "-f", file });
                    if (!r.Ok) { ctx.Log.Warn($"ssh: generating {type} host key failed: {r.StdErr.Trim()}"); continue; }
                    os.RestrictToAdmins(file);
                    changed = true;
                }
            }
        }
        else ctx.Log.Debug($"ssh: {dir} does not exist; OpenSSH Server is not installed");

        var keys = Cfg.StrList(cfg.Get("ssh_authorized_keys"));
        if (cfg.GetBool("allow_public_ssh_keys", true)) keys.AddRange(ctx.Instance.PublicKeys);
        if (Cfg.StrList(cfg.Get("ssh_import_id")) is { Count: > 0 } ids) keys.AddRange(SshUtil.ImportIds(ctx, ids));
        if (keys.Count > 0)
        {
            var user = UserConfig.DefaultUserName(cfg);
            if (user == null) ctx.Log.Warn("ssh: there is no default user to receive ssh_authorized_keys");
            else if (!os.UserExists(user)) ctx.Log.Warn($"ssh: default user '{user}' does not exist");
            else SshUtil.AuthorizeKeys(ctx, user, keys);
        }

        if (changed && os.ServiceExists("sshd")) os.RestartService("sshd");
    }
}

/// <summary>keys_to_console: writes the SSH host key fingerprints to the output log.</summary>
public sealed class KeysToConsoleModule : ModuleBase
{
    public override string Name => "keys_to_console";

    public override void Run(ModuleContext ctx)
    {
        if (!ctx.Config.GetDict("ssh").GetBool("emit_keys_to_console", true)) return;
        var dir = ctx.Os.SshConfigDir;
        if (!Directory.Exists(dir) || !ctx.Os.CommandExists("ssh-keygen")) return;
        var sb = new StringBuilder("-----BEGIN SSH HOST KEY FINGERPRINTS-----\n");
        var any = false;
        foreach (var pub in Directory.GetFiles(dir, "ssh_host_*_key.pub").OrderBy(f => f, StringComparer.Ordinal))
        {
            var r = ctx.Runner.Run("ssh-keygen", new[] { "-l", "-f", pub });
            if (!r.Ok) continue;
            sb.Append(r.StdOut.Trim()).Append('\n');
            any = true;
        }
        sb.Append("-----END SSH HOST KEY FINGERPRINTS-----\n");
        if (any) ctx.Output(sb.ToString());
    }
}
