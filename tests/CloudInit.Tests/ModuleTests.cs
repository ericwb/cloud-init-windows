using System.IO.Compression;
using System.Text;
using CloudInit.DataSources;
using CloudInit.Modules;
using CloudInit.Os;

namespace CloudInit.Tests;

public class ModuleTests : IDisposable
{
    readonly TestEnv _env = new();
    public void Dispose() => _env.Dispose();
    string P(string name) => _env.File_("out", name).Replace("\\", "/");

    // ---- write_files ----

    [Fact]
    public void WriteFiles_encodings_append_and_defer()
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionMode.Compress)) gz.Write(Encoding.UTF8.GetBytes("zipped"));
        var cfg = $"""
            write_files:
              - path: {P("plain.txt")}
                content: "hello\n"
                permissions: '0644'
                owner: root:root
              - path: {P("b64.txt")}
                encoding: b64
                content: {Convert.ToBase64String(Encoding.UTF8.GetBytes("decoded"))}
              - path: {P("gz.txt")}
                encoding: gz+b64
                content: {Convert.ToBase64String(ms.ToArray())}
              - path: {P("bin.dat")}
                content: !!binary |
                  AAEC
              - path: {P("plain.txt")}
                content: "more\n"
                append: true
              - path: {P("later.txt")}
                content: deferred
                defer: true
            """;
        var ctx = _env.Context(cfg);
        new WriteFilesModule(false).Run(ctx);
        Assert.Equal("hello\nmore\n", File.ReadAllText(P("plain.txt")));
        Assert.Equal("decoded", File.ReadAllText(P("b64.txt")));
        Assert.Equal("zipped", File.ReadAllText(P("gz.txt")));
        Assert.Equal(new byte[] { 0, 1, 2 }, File.ReadAllBytes(P("bin.dat")));
        Assert.False(File.Exists(P("later.txt")));
        new WriteFilesModule(true).Run(ctx);
        Assert.Equal("deferred", File.ReadAllText(P("later.txt")));
    }

    [Fact]
    public void WriteFiles_source_uri_and_bad_base64_is_reported()
    {
        _env.Http.Add("http://files/a", "from-url");
        var ctx = _env.Context($"write_files:\n  - path: {P("url.txt")}\n    source: {{uri: 'http://files/a', headers: {{X-A: b}}}}\n  - path: {P("bad.txt")}\n    encoding: b64\n    content: '!!!'\n");
        var e = Assert.Throws<ModuleException>(() => new WriteFilesModule(false).Run(ctx));
        Assert.Contains("bad.txt", e.Message);
        Assert.Equal("from-url", File.ReadAllText(P("url.txt")));
        Assert.Equal("b", _env.Http.Requests[0].Headers!["X-A"]);
    }

    // ---- hostname ----

    [Theory]
    [InlineData("hostname: web01", null, "web01", null)]
    [InlineData("fqdn: db.corp.example.com", null, "db", "corp.example.com")]
    [InlineData("hostname: app.example.org", null, "app", "example.org")]
    [InlineData("hostname: a\nfqdn: b.example.com", null, "a", "example.com")]
    [InlineData("{}", "meta.internal", "meta", "internal")]
    public void Hostname_resolution(string cfg, string? metaHost, string host, string? domain)
    {
        var r = HostnameModule.Resolve(YamlUtil.LoadMap(cfg), new InstanceData { LocalHostname = metaHost });
        Assert.Equal((host, domain), r);
    }

    [Fact]
    public void Hostname_truncates_to_15_chars_and_requests_reboot()
    {
        var ctx = _env.Context("hostname: a-very-long-hostname-indeed");
        new HostnameModule(false).Run(ctx);
        Assert.Contains("SetHostname(a-very-long-hos,)", _env.Os.Calls);
        Assert.True(ctx.RebootRequested);
        Assert.Contains(_env.Log.Warnings, w => w.Contains("15-character"));
    }

    [Fact]
    public void Hostname_noop_when_unchanged_or_preserved()
    {
        _env.Os.Hostname = "WEB01";
        var ctx = _env.Context("hostname: web01");
        new HostnameModule(true).Run(ctx);
        new HostnameModule(false).Run(_env.Context("hostname: other\npreserve_hostname: true"));
        Assert.Empty(_env.Os.Calls);
        Assert.False(ctx.RebootRequested);
        Assert.Throws<ModuleException>(() => new HostnameModule(false).Run(_env.Context("hostname: '12345'")));
    }

    [Fact]
    public void Etc_hosts_block_is_replaced_not_duplicated()
    {
        var m = new UpdateEtcHostsModule();
        m.Run(_env.Context("manage_etc_hosts: true\nfqdn: web01.example.com"));
        m.Run(_env.Context("manage_etc_hosts: localhost\nfqdn: web02.example.com"));
        var text = File.ReadAllText(_env.Os.HostsFilePath);
        Assert.Contains("127.0.0.1 localhost", text);
        Assert.Contains("127.0.0.1 web02.example.com web02", text);
        Assert.DoesNotContain("web01", text);
        Assert.Single(text.Split('\n'), l => l.TrimEnd('\r') == UpdateEtcHostsModule.Begin);
        m.Run(_env.Context("manage_etc_hosts: false\nfqdn: web03.example.com"));
        Assert.DoesNotContain("web03", File.ReadAllText(_env.Os.HostsFilePath));
    }

    // ---- simple system settings ----

    [Fact]
    public void Timezone_locale_keyboard_ntp_resolv_ca()
    {
        var ctx = _env.Context("""
            timezone: Europe/Berlin
            locale: de_DE.UTF-8
            keyboard: {layout: de}
            ntp: {servers: [a.example], pools: [b.example]}
            manage_resolv_conf: true
            resolv_conf: {nameservers: [1.1.1.1], searchdomains: [x.test], domain: y.test}
            ca_certs:
              remove_defaults: true
              trusted:
                - |
                  -----BEGIN CERTIFICATE-----
                  AAAA
                  -----END CERTIFICATE-----
            """);
        foreach (IModule m in new IModule[] { new TimezoneModule(), new LocaleModule(), new KeyboardModule(), new NtpModule(), new ResolvConfModule(), new CaCertsModule() })
            m.Run(ctx);
        Assert.Equal(new[]
        {
            "SetTimezone(W. Europe Standard Time)", "SetLocale(de-DE)", "SetKeyboardLayout(de-DE)", "ConfigureNtp(a.example,b.example,True)",
            "SetDns(1.1.1.1;y.test,x.test)", "ImportCaCertificate(cloud-init-ca-cert-1.crt)",
        }, _env.Os.Calls);
        Assert.Contains(_env.Log.Warnings, w => w.Contains("remove_defaults"));
    }

    [Fact]
    public void Timezone_and_locale_edge_cases()
    {
        Assert.Equal("UTC", TimezoneModule.ToWindowsId("Etc/UTC"));
        Assert.Equal("Pacific Standard Time", TimezoneModule.ToWindowsId("America/Los_Angeles"));
        Assert.Equal("Pacific Standard Time", TimezoneModule.ToWindowsId("Pacific Standard Time"));
        Assert.Null(LocaleModule.ToWindowsLocale("C.UTF-8"));
        Assert.Equal("en-GB", LocaleModule.ToWindowsLocale("en_GB"));
        new NtpModule().Run(_env.Context("ntp: {enabled: false}"));
        Assert.Equal("ConfigureNtp(,False)", _env.Os.Calls.Single());
    }

    // ---- users, passwords, ssh ----

    [Fact]
    public void Default_user_is_created_when_users_is_absent()
    {
        var ctx = _env.Context("password: Sup3r!secret\nssh_authorized_keys: [ssh-rsa AAAA me]");
        new UsersGroupsModule().Run(ctx);
        Assert.Equal(new[] { "CreateUser(Admin)", "AddUserToGroup(Admin,Administrators)" }, _env.Os.Calls);
        Assert.Equal("Sup3r!secret", _env.Os.PasswordsSet["Admin"]);
        Assert.Equal("Admin", UserConfig.DefaultUserName(ctx.Config));
    }

    [Fact]
    public void Users_groups_sudo_keys_and_unsupported_fields()
    {
        _env.Http.Add("https://github.com/octo.keys", "ssh-ed25519 GGGG octo\n");
        var ctx = _env.Context("""
            groups:
              - devs: [alice]
              - ops
            users:
              - default
              - name: alice
                gecos: Alice A
                plain_text_passwd: Al1ce!pass
                sudo: ALL=(ALL) NOPASSWD:ALL
                shell: /bin/bash
                ssh_authorized_keys: [ssh-rsa AAAA alice]
                ssh_import_id: [gh:octo]
              - name: bob
                groups: ops, newgroup
                passwd: $6$salt$hash
                expiredate: '2030-12-31'
                ssh_authorized_keys:
                  - ssh-rsa BBBB bob
            user: {name: winadmin}
            """);
        new UsersGroupsModule().Run(ctx);
        var os = _env.Os;
        Assert.Equal(new[] { "winadmin", "alice", "bob" }.OrderBy(x => x), os.Users.OrderBy(x => x));
        Assert.Contains("alice", os.Groups["Administrators"]);
        Assert.Contains("alice", os.Groups["devs"]);
        Assert.DoesNotContain("bob", os.Groups["Administrators"]);
        Assert.Contains("bob", os.Groups["newgroup"]);
        Assert.Equal("Al1ce!pass", os.PasswordsSet["alice"]);
        Assert.True(os.PasswordsSet["bob"].Length >= 20);
        Assert.Contains("SetUserExpiry(bob,2030-12-31)", os.Calls);
        Assert.Contains(_env.Log.Warnings, w => w.Contains("hashed passwords") && w.Contains("bob"));

        var adminKeys = File.ReadAllText(Path.Combine(os.SshConfigDir, "administrators_authorized_keys"));
        Assert.Equal("ssh-rsa AAAA alice\nssh-ed25519 GGGG octo\n", adminKeys);
        Assert.Contains("RestrictToAdmins(administrators_authorized_keys)", os.Calls);
        Assert.Equal("ssh-rsa BBBB bob\n", File.ReadAllText(_env.File_("os", "Users", "bob", ".ssh", "authorized_keys")));
        Assert.Contains("RestrictToUser(authorized_keys,bob)", os.Calls);
        Assert.Equal("winadmin", UserConfig.DefaultUserName(ctx.Config));
    }

    [Fact]
    public void Existing_users_are_not_recreated_and_long_names_fail()
    {
        _env.Os.Users.Add("Administrator");
        var ctx = _env.Context("users:\n  - name: Administrator\n    plain_text_passwd: N3w!passw0rd\n  - name: this-name-is-way-too-long-for-windows\n");
        var e = Assert.Throws<ModuleException>(() => new UsersGroupsModule().Run(ctx));
        Assert.Contains("20 characters", e.Message);
        Assert.Equal(new[] { "SetUserPassword(Administrator)" }, _env.Os.Calls);
        Assert.Null(UserConfig.DefaultUserName(ctx.Config));
    }

    [Fact]
    public void Authorized_keys_are_not_duplicated()
    {
        _env.Os.Users.Add("alice");
        var ctx = _env.Context("{}");
        SshUtil.AuthorizeKeys(ctx, "alice", new[] { "ssh-rsa A a", "ssh-rsa B b" });
        SshUtil.AuthorizeKeys(ctx, "alice", new[] { "ssh-rsa B b", "ssh-rsa C c" });
        Assert.Equal("ssh-rsa A a\nssh-rsa B b\nssh-rsa C c\n", File.ReadAllText(_env.File_("os", "Users", "alice", ".ssh", "authorized_keys")));
    }

    [Fact]
    public void Set_passwords_list_random_hash_and_expire()
    {
        foreach (var u in new[] { "Admin", "alice", "bob", "carol" }) _env.Os.Users.Add(u);
        var ctx = _env.Context("""
            password: Def4ult!pw
            chpasswd:
              users:
                - {name: alice, password: Al1ce!pw, type: text}
                - {name: bob, type: RANDOM}
                - {name: carol, password: $6$rounds=4096$salt$hash, type: hash}
              list: |
                ghost:Wh0!cares
            """);
        new SetPasswordsModule().Run(ctx);
        var os = _env.Os;
        Assert.Equal("Def4ult!pw", os.PasswordsSet["Admin"]);
        Assert.Equal("Al1ce!pw", os.PasswordsSet["alice"]);
        Assert.False(os.PasswordsSet.ContainsKey("carol"));
        Assert.Contains("bob:" + os.PasswordsSet["bob"], Assert.Single(_env.Output));
        Assert.Equal(3, os.Calls.Count(c => c.StartsWith("ExpireUserPassword")));
        Assert.Contains(_env.Log.Warnings, w => w.Contains("ghost"));
        Assert.Contains(_env.Log.Warnings, w => w.Contains("hashed") && w.Contains("carol"));
    }

    [Fact]
    public void Expire_false_and_ssh_pwauth_edit_sshd_config()
    {
        _env.Os.Users.Add("alice");
        _env.Os.Services.Add("sshd");
        Directory.CreateDirectory(_env.Os.SshConfigDir);
        var sshd = Path.Combine(_env.Os.SshConfigDir, "sshd_config");
        File.WriteAllText(sshd, "#PasswordAuthentication yes\nPubkeyAuthentication yes\nMatch Group administrators\n  PasswordAuthentication yes\n");
        new SetPasswordsModule().Run(_env.Context("chpasswd: {expire: false, list: ['alice:Al1ce!pw']}\nssh_pwauth: false"));
        Assert.Equal("PasswordAuthentication no\nPubkeyAuthentication yes\nMatch Group administrators\n  PasswordAuthentication yes\n", File.ReadAllText(sshd).Replace("\r\n", "\n"));
        Assert.Equal(new[] { "SetUserPassword(alice)", "RestartService(sshd)" }, _env.Os.Calls);
        _env.Os.Calls.Clear();
        new SetPasswordsModule().Run(_env.Context("ssh_pwauth: false"));
        Assert.Empty(_env.Os.Calls);
    }

    [Fact]
    public void Password_generator_meets_complexity()
    {
        for (var i = 0; i < 50; i++)
        {
            var p = Passwords.Generate();
            Assert.Equal(20, p.Length);
            Assert.Contains(p, char.IsLower);
            Assert.Contains(p, char.IsUpper);
            Assert.Contains(p, char.IsDigit);
            Assert.Contains(p, c => !char.IsLetterOrDigit(c));
        }
    }

    [Fact]
    public void Ssh_host_keys_and_metadata_keys()
    {
        var os = _env.Os;
        os.Users.Add("Admin");
        os.Groups["Administrators"].Add("Admin");
        os.Services.Add("sshd");
        os.Commands.Add("ssh-keygen");
        Directory.CreateDirectory(os.SshConfigDir);
        File.WriteAllText(Path.Combine(os.SshConfigDir, "ssh_host_rsa_key"), "old");
        File.WriteAllText(Path.Combine(os.SshConfigDir, "ssh_host_rsa_key.pub"), "old");
        File.WriteAllText(Path.Combine(os.SshConfigDir, "sshd_config"), "keep");
        var ctx = _env.Context("ssh_keys:\n  ed25519_private: |\n    PRIVATE\n  ed25519_public: ssh-ed25519 HOST\nssh_genkeytypes: [rsa, ed25519]\nssh_authorized_keys: [ssh-rsa CFG cfg]\n",
            new InstanceData { InstanceId = "iid-1", PublicKeys = { "ssh-rsa META meta" } });
        new SshModule().Run(ctx);
        Assert.Equal("PRIVATE\n", File.ReadAllText(Path.Combine(os.SshConfigDir, "ssh_host_ed25519_key")));
        Assert.Equal("ssh-ed25519 HOST\n", File.ReadAllText(Path.Combine(os.SshConfigDir, "ssh_host_ed25519_key.pub")));
        Assert.False(File.Exists(Path.Combine(os.SshConfigDir, "ssh_host_rsa_key.pub")));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(os.SshConfigDir, "sshd_config")));
        // Only rsa is generated: ed25519 was supplied.
        var gen = Assert.Single(_env.Runner.Calls);
        Assert.Equal(new[] { "-q", "-t", "rsa", "-N", "" }, gen.Args.Take(5));
        Assert.Equal("ssh-rsa CFG cfg\nssh-rsa META meta\n", File.ReadAllText(Path.Combine(os.SshConfigDir, "administrators_authorized_keys")));
        Assert.Equal("RestartService(sshd)", os.Calls.Last());
    }

    [Fact]
    public void Ssh_without_openssh_and_install_extension()
    {
        new SshModule().Run(_env.Context("ssh_deletekeys: true"));
        Assert.Empty(_env.Os.Calls);
        new SshModule().Run(_env.Context("ssh: {install_server: true}\nallow_public_ssh_keys: false"));
        Assert.Equal("InstallOpenSshServer()", _env.Os.Calls[0]);
    }

    // ---- commands and scripts ----

    [Fact]
    public void Shell_script_for_cmd_and_powershell()
    {
        var items = YamlUtil.LoadMap("c:\n  - echo hello & echo there\n  - [msiexec, /i, 'C:\\my app\\x.msi', /qn, '50%']\n  - ~\n").GetList("c")!;
        var (cmd, ext) = ShellScript.Build(items, "cmd");
        Assert.Equal(".cmd", ext);
        Assert.Equal("@echo off\r\necho hello & echo there\r\nmsiexec /i \"C:\\my app\\x.msi\" /qn 50%%\r\n", cmd);
        var (ps, psExt) = ShellScript.Build(items, "powershell");
        Assert.Equal(".ps1", psExt);
        Assert.Equal("echo hello & echo there\r\n& 'msiexec' '/i' 'C:\\my app\\x.msi' '/qn' '50%'\r\n", ps);
    }

    [Fact]
    public void Runcmd_writes_a_script_and_scripts_user_runs_it_in_order()
    {
        var ctx = _env.Context("runcmd:\n  - echo one\n");
        new RunCmdModule().Run(ctx);
        var dir = _env.Paths.InstanceScriptsDir("iid-1");
        File.WriteAllText(Path.Combine(dir, "part-001.ps1"), "#ps1_x86\nWrite-Host hi\n");
        File.WriteAllText(Path.Combine(dir, "notes.txt"), "not a script");
        new ScriptsModule("scripts_user", Frequency.PerInstance, c => c.Paths.InstanceScriptsDir(c.InstanceId)).Run(ctx);
        Assert.Equal(2, _env.Runner.Calls.Count);
        Assert.EndsWith("powershell.exe", _env.Runner.Calls[0].File);
        Assert.Contains("SysWOW64", _env.Runner.Calls[0].File);
        Assert.Equal(new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(dir, "part-001.ps1") }, _env.Runner.Calls[0].Args);
        Assert.Equal("cmd.exe", _env.Runner.Calls[1].File);
        Assert.Equal("iid-1", _env.Runner.Calls[1].Env!["INSTANCE_ID"]);
        Assert.Contains(_env.Log.Warnings, w => w.Contains("notes.txt"));
    }

    [Fact]
    public void Script_failures_and_reboot_exit_code()
    {
        var ctx = _env.Context("{}");
        var dir = _env.File_("scripts");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "a.cmd"), "exit 3");
        File.WriteAllText(Path.Combine(dir, "b.cmd"), "exit 1001");
        _env.Runner.Handler = c => new CommandResult(c.Args.Last().EndsWith("a.cmd") ? 3 : 1001, "out", "");
        var e = Assert.Throws<ModuleException>(() => ScriptRunner.RunDirectory(ctx, dir));
        Assert.Contains("a.cmd (exit 3)", e.Message);
        Assert.DoesNotContain("b.cmd", e.Message);
        Assert.True(ctx.RebootRequested);
        Assert.Equal(new[] { "out", "out" }, _env.Output);
    }

    [Fact]
    public void Bootcmd_runs_now_and_cleans_up()
    {
        var ctx = _env.Context("bootcmd:\n  - echo early\nsystem_info: {shell: powershell}");
        new BootCmdModule().Run(ctx);
        var call = Assert.Single(_env.Runner.Calls);
        Assert.EndsWith("bootcmd.ps1", call.Args.Last());
        Assert.False(File.Exists(call.Args.Last()));
    }

    [Fact]
    public void Packages_with_choco_winget_and_reboot_code()
    {
        _env.Os.Commands.Add("choco");
        _env.Os.RebootPending = true;
        _env.Runner.Handler = c => c.Args.Contains("vim") ? new CommandResult(3010, "", "") : c.Args.Contains("broken") ? new CommandResult(1, "", "boom") : null;
        var ctx = _env.Context("""
            package_upgrade: true
            package_reboot_if_required: true
            packages:
              - git
              - [vim, 9.1.0]
              - broken
              - winget: [Microsoft.PowerShell]
              - apt: [curl]
            """);
        var e = Assert.Throws<ModuleException>(() => new PackagesModule().Run(ctx));
        Assert.Contains("choco install broken", e.Message);
        Assert.Equal(new[]
        {
            "choco upgrade all -y --no-progress",
            "choco install git -y --no-progress",
            "choco install vim -y --no-progress --version 9.1.0",
            "choco install broken -y --no-progress",
            "winget install --id Microsoft.PowerShell --exact --silent --scope machine --accept-package-agreements --accept-source-agreements --disable-interactivity",
        }, _env.Runner.Lines);
        Assert.True(ctx.RebootRequested);
        Assert.Contains(_env.Log.Warnings, w => w.Contains("'apt'"));
    }

    [Fact]
    public void Packages_without_a_manager_fail_clearly()
    {
        var e = Assert.Throws<ModuleException>(() => new PackagesModule().Run(_env.Context("packages: [git]")));
        Assert.Contains("no package manager", e.Message);
    }

    // ---- disks ----

    [Theory]
    [InlineData("1", 1, null, null, null)]
    [InlineData("disk2.3", 2, 3, null, null)]
    [InlineData(@"\\.\PhysicalDrive4", 4, null, null, null)]
    [InlineData("/dev/sdb", 1, null, null, null)]
    [InlineData("/dev/vdc2", 2, 2, null, null)]
    [InlineData("/dev/nvme1n1p3", 1, 3, null, null)]
    [InlineData("LABEL=data", null, null, "data", null)]
    [InlineData("e:", null, null, null, "E")]
    public void Disk_names(string name, int? disk, int? part, string? label, string? letter)
    {
        Assert.Equal(new VolumeRef(disk, part, label, letter), DiskNames.Parse(name));
    }

    [Fact]
    public void Disk_setup_fs_setup_mounts_swap_growpart()
    {
        Assert.Null(DiskNames.Parse("ephemeral0"));
        var ctx = _env.Context("""
            disk_setup:
              /dev/sdb: {table_type: gpt, layout: [60, 40], overwrite: true}
              disk2: {layout: true}
              ephemeral0: {layout: true}
            fs_setup:
              - {device: /dev/sdb, partition: 2, filesystem: ntfs, label: logs}
              - {device: disk2, filesystem: ext4}
            mounts:
              - [/dev/sdb1, 'D:']
              - [LABEL=logs, 'C:\logs']
              - [/dev/sdc, none]
              - [swap, none, swap]
            swap: {filename: /swap.img, size: 2G, maxsize: 4294967296}
            growpart: {devices: ['/', 'D:']}
            """);
        new DiskSetupModule().Run(ctx);
        new MountsModule().Run(ctx);
        new GrowpartModule().Run(ctx);
        Assert.Equal(new[]
        {
            "SetupDisk(1,gpt,60/40,True)", "SetupDisk(2,gpt,full,False)", "FormatVolume(disk1.2,NTFS,logs,False)",
            "MountVolume(disk1.1,D:)", @"MountVolume(LABEL=logs,C:\logs)", "SetPageFile(2048,4096)",
            "ExtendVolume(C)", "ExtendVolume(D)",
        }, _env.Os.Calls);
        Assert.Contains(_env.Log.Warnings, w => w.Contains("ephemeral0"));
        Assert.Contains(_env.Log.Warnings, w => w.Contains("ext4"));
        _env.Os.Calls.Clear();
        new GrowpartModule().Run(_env.Context("growpart: {mode: off}"));
        Assert.Empty(_env.Os.Calls);
    }

    // ---- final stage ----

    [Fact]
    public void Phone_home_posts_selected_fields()
    {
        _env.Http.Add("http://home/iid-1", "ok");
        new PhoneHomeModule().Run(_env.Context("hostname: web01\nfqdn: web01.example.com\nphone_home: {url: 'http://home/$INSTANCE_ID', post: [instance_id, fqdn, pub_key_rsa], tries: 1}"));
        var req = _env.Http.Requests.Single();
        Assert.Equal("POST", req.Method);
        Assert.Equal("instance_id=iid-1&fqdn=web01.example.com", req.Body);
        Assert.Throws<ModuleException>(() => new PhoneHomeModule().Run(_env.Context("phone_home: {url: 'http://nowhere/', tries: 1}")));
    }

    [Fact]
    public void Power_state_delay_condition_and_validation()
    {
        var ctx = _env.Context("power_state: {mode: reboot, delay: '+2', message: bye}");
        new PowerStateModule().Run(ctx);
        Assert.Equal(new PowerRequest(PowerAction.Reboot, 120, "bye"), ctx.Power);

        ctx = _env.Context("power_state: {mode: poweroff, condition: false}");
        new PowerStateModule().Run(ctx);
        Assert.Null(ctx.Power);

        _env.Runner.Handler = _ => new CommandResult(1, "", "");
        ctx = _env.Context("power_state: {mode: halt, condition: 'exit 1'}");
        new PowerStateModule().Run(ctx);
        Assert.Null(ctx.Power);
        _env.Runner.Handler = null;
        new PowerStateModule().Run(ctx);
        Assert.Equal(PowerAction.PowerOff, ctx.Power!.Action);

        Assert.Throws<ModuleException>(() => new PowerStateModule().Run(_env.Context("power_state: {mode: hibernate}")));
    }

    [Fact]
    public void Final_message_and_unsupported_keys()
    {
        new FinalMessageModule().Run(_env.Context("final_message: 'done $datasource v$version'"));
        Assert.Equal($"done NoCloud v{CloudInitVersion.Value}\n", _env.Output.Single());
        new UnsupportedKeysModule().Run(_env.Context("apt: {}\nsnap: {}\nresize_rootfs: true\nhostname: x"));
        var w = Assert.Single(_env.Log.Warnings);
        Assert.Contains("apt, snap", w);
        Assert.DoesNotContain("resize_rootfs", w);
    }

    [Fact]
    public void Schema_checker()
    {
        var issues = SchemaChecker.Check(YamlUtil.LoadMap("""
            hostname: this-is-a-very-long-name
            runcmd: echo hi
            write_files: [{content: x}]
            apt: {}
            resize_rootfs: false
            bogus_key: 1
            users: [{name: a, passwd: x}]
            """));
        Assert.Contains(issues, i => i.IsError && i.Message.StartsWith("runcmd: expected list"));
        Assert.Contains(issues, i => i.IsError && i.Message.StartsWith("write_files: every entry"));
        Assert.Contains(issues, i => i.IsError && i.Message == "bogus_key: unknown key");
        Assert.Contains(issues, i => !i.IsError && i.Message.StartsWith("apt: not supported"));
        Assert.Contains(issues, i => !i.IsError && i.Message.StartsWith("resize_rootfs: accepted"));
        Assert.Contains(issues, i => !i.IsError && i.Message.Contains("truncated"));
        Assert.Contains(issues, i => !i.IsError && i.Message.Contains("hashed password"));
        Assert.Empty(SchemaChecker.Check(YamlUtil.LoadMap("hostname: ok\nruncmd: [a]\nntp: ~\nlocale: false\nssh_pwauth: 'yes'")));
    }

    [Fact]
    public void Every_default_module_name_resolves_and_names_are_unique()
    {
        var all = ModuleRegistry.All();
        Assert.Equal(all.Count, all.Select(m => m.Name).Distinct().Count());
        var cfg = ModuleRegistry.DefaultConfig();
        foreach (var key in new[] { "cloud_init_modules", "cloud_config_modules", "cloud_final_modules" })
            foreach (var name in Cfg.StrList(cfg[key]))
                Assert.Contains(all, m => m.Name == name);
    }
}
