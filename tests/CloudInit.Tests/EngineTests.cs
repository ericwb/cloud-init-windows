using CloudInit.Cli;
using CloudInit.DataSources;
using CloudInit.Engine;
using CloudInit.Modules;

namespace CloudInit.Tests;

public class EngineTests : IDisposable
{
    readonly TestEnv _env = new();
    public void Dispose() => _env.Dispose();

    const string UserData = """
        #cloud-config
        hostname: web01
        timezone: Europe/Berlin
        users:
          - default
        password: Adm1n!passw0rd
        chpasswd: {expire: false}
        bootcmd:
          - echo boot
        runcmd:
          - echo run
        final_message: all done
        apt: {}
        """;

    List<StageOutcome> Boot() => _env.Engine.RunAll();

    [Fact]
    public void First_boot_reboots_for_the_hostname_then_resumes()
    {
        _env.Seed(UserData);
        var first = Boot();
        // local + network, then a reboot for the computer name.
        Assert.Equal(new[] { Stage.Local, Stage.Network }, first.Select(o => o.Stage));
        Assert.All(first, o => Assert.True(o.Ok, string.Join("; ", o.Errors)));
        Assert.Equal("Shutdown(Reboot,5)", _env.Os.Calls.Last());
        Assert.Contains("CreateUser(Admin)", _env.Os.Calls);
        Assert.DoesNotContain("SetTimezone(W. Europe Standard Time)", _env.Os.Calls);
        Assert.Equal("running", StatusStore.Load(_env.Paths).Summary());
        Assert.Single(_env.Runner.Calls, c => c.Args.Last().EndsWith("bootcmd.cmd"));

        _env.Os.Calls.Clear();
        _env.Runner.Calls.Clear();
        var second = Boot();
        Assert.Equal(4, second.Count);
        Assert.All(second, o => Assert.True(o.Ok, string.Join("; ", o.Errors)));
        // Per-instance work is not repeated; per-boot work is; the later stages now run.
        Assert.DoesNotContain("CreateUser(Admin)", _env.Os.Calls);
        Assert.DoesNotContain(_env.Os.Calls, c => c.StartsWith("Shutdown"));
        Assert.Contains("SetTimezone(W. Europe Standard Time)", _env.Os.Calls);
        Assert.Contains("SetUserPassword(Admin)", _env.Os.Calls);
        Assert.Single(_env.Runner.Calls, c => c.Args.Last().EndsWith("bootcmd.cmd"));
        Assert.Single(_env.Runner.Calls, c => c.Args.Last().EndsWith("runcmd.cmd"));
        Assert.Contains("all done\n", _env.Output);
        Assert.Contains(_env.Log.Warnings, w => w.Contains("not supported on Windows") && w.Contains("apt"));

        var status = StatusStore.Load(_env.Paths);
        Assert.Equal("done", status.Summary());
        Assert.Equal("NoCloud", status.DataSource);
        Assert.Contains("\"datasource\": \"NoCloud\"", File.ReadAllText(_env.Paths.ResultFile));
        Assert.Equal("iid-1", File.ReadAllText(_env.Paths.InstanceIdFile));
    }

    [Fact]
    public void Third_boot_only_repeats_per_boot_modules_and_a_new_instance_starts_over()
    {
        _env.Seed(UserData);
        Boot();
        Boot();
        _env.Os.Calls.Clear();
        _env.Runner.Calls.Clear();
        _env.Output.Clear();
        Boot();
        Assert.DoesNotContain(_env.Os.Calls, c => c.StartsWith("SetTimezone") || c.StartsWith("CreateUser") || c.StartsWith("SetUserPassword"));
        Assert.Equal(new[] { "ExtendVolume(C)" }, _env.Os.Calls);
        Assert.Single(_env.Runner.Calls);
        Assert.Contains("all done\n", _env.Output);

        _env.Seed(UserData.Replace("web01", "web02"), "instance-id: iid-2\n");
        _env.Os.Calls.Clear();
        _env.Os.Users.Clear();
        Boot();
        Assert.Contains("SetHostname(web02,)", _env.Os.Calls);
        Assert.Contains("CreateUser(Admin)", _env.Os.Calls);
        Assert.Equal("iid-1", File.ReadAllText(_env.Paths.PreviousInstanceIdFile));
    }

    [Fact]
    public void Scripts_boothooks_and_vendor_data_are_laid_out_and_run()
    {
        var seed = Path.Combine(_env.Paths.SeedDir, "nocloud");
        _env.Seed("#cloud-config-archive\n- |\n  #ps1\n  Write-Host user\n- |\n  #cloud-boothook\n  rem cmd\n  echo hook\n- type: text/x-shellscript-per-boot\n  content: |\n    rem cmd\n    echo each boot\n- |\n  #cloud-config\n  preserve_hostname: true\n  timezone: UTC\n");
        File.WriteAllText(Path.Combine(seed, "vendor-data"), "#cloud-config\ntimezone: Asia/Tokyo\nlocale: ja_JP\n");
        var o = Boot();
        Assert.Equal(4, o.Count);
        Assert.All(o, x => Assert.True(x.Ok, string.Join("; ", x.Errors)));
        // User-data wins over vendor-data; vendor-only keys still apply.
        Assert.Contains("SetTimezone(UTC)", _env.Os.Calls);
        Assert.Contains("SetLocale(ja-JP)", _env.Os.Calls);
        var ran = _env.Runner.Calls.Select(c => Path.GetFileName(c.Args.Last())).ToList();
        Assert.Equal(new[] { "part-002.cmd", "part-003.cmd", "part-001.ps1" }, ran);
        Assert.True(File.Exists(Path.Combine(_env.Paths.InstancePerBootScriptsDir("iid-1"), "part-003.cmd")));

        _env.Runner.Calls.Clear();
        Boot();
        // Second boot: the boothook and the per-boot script run again, the per-instance script does not.
        Assert.Equal(new[] { "part-002.cmd", "part-003.cmd" }, _env.Runner.Calls.Select(c => Path.GetFileName(c.Args.Last())));
    }

    [Fact]
    public void Generated_per_boot_scripts_follow_the_current_instance_and_seed()
    {
        File.WriteAllText(Path.Combine(_env.Paths.PerBootScripts, "local.cmd"), "echo local");
        const string config = "#cloud-config\npreserve_hostname: true\n";
        const string scripts = "#cloud-config-archive\n- type: text/x-shellscript-per-boot\n  filename: remote.cmd\n  content: |\n    rem cmd\n    echo remote\n- |\n  #cloud-config\n  preserve_hostname: true\n";

        void CheckBoot(string userData, string id, params string[] expected)
        {
            _env.Seed(userData, $"instance-id: {id}\n");
            _env.Runner.Calls.Clear();
            Assert.All(Boot(), stage => Assert.True(stage.Ok, string.Join("; ", stage.Errors)));
            Assert.Equal(expected, _env.Runner.Calls.Select(c => Path.GetFileName(c.Args.Last())));
        }

        CheckBoot(scripts, "iid-1", "local.cmd", "remote.cmd");
        CheckBoot(config, "iid-2", "local.cmd");
        CheckBoot(scripts, "iid-2", "local.cmd", "remote.cmd");
        CheckBoot(config, "iid-2", "local.cmd");
    }

    [Fact]
    public void Network_config_is_applied_once_per_instance_in_the_local_stage()
    {
        _env.Seed("#cloud-config\npreserve_hostname: true\n");
        File.WriteAllText(Path.Combine(_env.Paths.SeedDir, "nocloud", "network-config"),
            "version: 2\nethernets:\n  nic0:\n    match: {macaddress: '00:11:22:33:44:55'}\n    addresses: [10.0.0.9/24]\n    gateway4: 10.0.0.1\n");
        var local = _env.Engine.RunStage(Stage.Local);
        Assert.True(local.Ok);
        Assert.Equal("10.0.0.9/24", _env.Os.AppliedNetwork!.Interfaces.Single().Addresses.Single());
        _env.Engine.RunStage(Stage.Network);
        _env.Engine.RunStage(Stage.Local);
        Assert.Single(_env.Os.Calls, c => c == "ApplyNetwork()");
    }

    [Fact]
    public void Failed_network_setup_retries_until_it_succeeds()
    {
        _env.Seed("#cloud-config\npreserve_hostname: true\n");
        File.WriteAllText(Path.Combine(_env.Paths.SeedDir, "nocloud", "network-config"),
            "version: 2\nethernets:\n  nic0:\n    addresses: [10.0.0.9/24]\n");
        _env.Os.FailNetwork = true;
        Assert.Contains("network setup failed", _env.Engine.RunStage(Stage.Local).Errors);
        Assert.Null(_env.Os.AppliedNetwork);

        _env.Os.FailNetwork = false;
        Assert.True(_env.Engine.RunStage(Stage.Local).Ok);
        Assert.Equal("10.0.0.9/24", _env.Os.AppliedNetwork!.Interfaces.Single().Addresses.Single());
        Assert.True(_env.Engine.RunStage(Stage.Local).Ok);
        Assert.Equal(2, _env.Os.Calls.Count(c => c == "ApplyNetwork()"));
    }

    [Fact]
    public void System_config_can_disable_network_and_set_defaults()
    {
        _env.Seed("#cloud-config\npreserve_hostname: true\n");
        File.WriteAllText(Path.Combine(_env.Paths.SeedDir, "nocloud", "network-config"), "version: 2\nethernets: {eth0: {dhcp4: true}}\n");
        File.WriteAllText(_env.Paths.ConfigFile, "network: {config: disabled}\nsystem_info:\n  default_user: {name: cloudadmin}\n");
        File.WriteAllText(Path.Combine(_env.Paths.ConfigDir, "50-site.cfg"), "timezone: UTC\ncloud_config_modules: [timezone, [runcmd, always], no_such_module, resizefs]\n");
        var o = Boot();
        Assert.All(o, x => Assert.True(x.Ok, string.Join("; ", x.Errors)));
        Assert.DoesNotContain("ApplyNetwork()", _env.Os.Calls);
        Assert.Contains("CreateUser(cloudadmin)", _env.Os.Calls);
        Assert.Contains("AddUserToGroup(cloudadmin,Administrators)", _env.Os.Calls);
        Assert.Contains("SetTimezone(UTC)", _env.Os.Calls);
    }

    [Fact]
    public void No_datasource_falls_back_to_none_or_fails_when_none_is_not_allowed()
    {
        var o = Boot();
        Assert.All(o, x => Assert.True(x.Ok, string.Join("; ", x.Errors)));
        Assert.Equal("None", o.Last().Instance!.DataSource);
        Assert.Contains("CreateUser(Admin)", _env.Os.Calls);

        File.WriteAllText(_env.Paths.ConfigFile, "datasource_list: [NoCloud, ConfigDrive]\n");
        _env.Engine.RunStage(Stage.Local);
        var net = _env.Engine.RunStage(Stage.Network);
        Assert.Equal("no datasource found", net.Errors.Single());
        Assert.Equal("the init stage has not run for this boot; run `cloud-init init` first", _env.Engine.RunStage(Stage.Config).Errors.Single());
    }

    [Fact]
    public void A_failing_module_is_recorded_and_the_rest_still_run()
    {
        _env.Seed("#cloud-config\npreserve_hostname: true\npackages: [git]\ntimezone: UTC\nfinal_message: finished\n");
        var o = Boot();
        Assert.Equal(4, o.Count);
        Assert.Contains("module package_update_upgrade_install failed", o[3].Errors.Single());
        Assert.Contains("finished\n", _env.Output);
        var status = StatusStore.Load(_env.Paths);
        Assert.Equal("error", status.Summary());
        Assert.Single(status.AllErrors());
    }

    [Fact]
    public void Reboots_are_capped_per_instance_and_can_be_disallowed()
    {
        _env.Seed("#cloud-config\npreserve_hostname: true\n");
        File.WriteAllText(Path.Combine(_env.Paths.PerBootScripts, "always-reboot.cmd"), "exit 1001");
        _env.Runner.Handler = _ => new CommandResult(1001, "", "");
        for (var i = 0; i < CloudInitEngine.MaxRebootsPerInstance + 2; i++) Boot();
        Assert.Equal(CloudInitEngine.MaxRebootsPerInstance, _env.Os.Calls.Count(c => c.StartsWith("Shutdown")));
        Assert.Contains(_env.Log.Errors, e => e.Contains("not rebooting again"));

        _env.Seed("#cloud-config\npreserve_hostname: true\nsystem_info: {allow_reboot: false}\n", "instance-id: iid-noreboot\n");
        _env.Os.Calls.Clear();
        Boot();
        Assert.DoesNotContain(_env.Os.Calls, c => c.StartsWith("Shutdown"));
        Assert.Contains(_env.Log.Warnings, w => w.Contains("allow_reboot is false"));
    }

    [Fact]
    public void State_directory_is_restricted_to_administrators_once()
    {
        File.Delete(_env.Paths.SecuredMarker);
        _env.Seed("#cloud-config\npreserve_hostname: true\n");
        Boot();
        Boot();
        Assert.Single(_env.Os.Calls, c => c == "RestrictToAdmins(root)");
        // clean keeps the marker, so the directory is not re-secured needlessly but stays protected.
        Assert.True(File.Exists(_env.Paths.SecuredMarker));
    }

    [Fact]
    public void Power_state_runs_after_the_final_stage()
    {
        _env.Seed("#cloud-config\npreserve_hostname: true\npower_state: {mode: poweroff, delay: now}\n");
        Boot();
        Assert.Equal("Shutdown(PowerOff,0)", _env.Os.Calls.Last());
        Assert.Equal("done", StatusStore.Load(_env.Paths).Summary());
    }

    [Fact]
    public void Disabled_file_stops_everything_and_clean_resets_state()
    {
        File.WriteAllText(_env.Paths.DisabledFile, "");
        Assert.True(Boot().Single().Disabled);
        Assert.Empty(_env.Os.Calls);
        Assert.Equal("disabled", StatusStore.Load(_env.Paths).Summary());
        File.Delete(_env.Paths.DisabledFile);

        _env.Seed("#cloud-config\npreserve_hostname: true\ntimezone: UTC\n");
        Boot();
        _env.Os.Calls.Clear();
        _env.Engine.Clean(logs: true, seed: false);
        Assert.False(Directory.Exists(_env.Paths.InstancesDir));
        Assert.Equal("not started", StatusStore.Load(_env.Paths).Summary());
        Boot();
        Assert.Contains("SetTimezone(UTC)", _env.Os.Calls);
    }

    [Fact]
    public void Single_runs_a_module_again_and_binary_write_files_survive_the_cache()
    {
        var target = _env.File_("bin.dat").Replace("\\", "/");
        _env.Seed($"#cloud-config\npreserve_hostname: true\ntimezone: UTC\nwrite_files:\n  - path: {target}\n    content: !!binary |\n      AAEC/w==\n    defer: true\n");
        Boot();
        Assert.Equal(new byte[] { 0, 1, 2, 255 }, File.ReadAllBytes(target));
        _env.Os.Calls.Clear();
        var o = _env.Engine.RunSingle("timezone");
        Assert.True(o.Ok);
        Assert.Equal(new[] { "SetTimezone(UTC)" }, _env.Os.Calls);
        Assert.Contains("unknown module", _env.Engine.RunSingle("nope").Errors.Single());
    }

    // ---- command line ----

    (int Code, string Out, string Err) Cli(params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var full = new[] { "--root", _env.Paths.Root }.Concat(args).ToArray();
        var code = Program.Run(full, o, e, (_, _) => _env.Engine);
        return (code, o.ToString(), e.ToString());
    }

    [Fact]
    public void Cli_stages_status_query_and_schema()
    {
        Assert.Equal("status: not started", Cli("status").Out.Trim());
        Assert.Equal(1, Cli("query", "v1.instance_id").Code);

        _env.Seed("#cloud-config\ntimezone: UTC\nhostname: web01\n");
        Assert.Equal(0, Cli("init", "--local").Code);
        var init = Cli("init");
        Assert.Equal(0, init.Code);
        Assert.Contains("a reboot is required", init.Err);
        Assert.Equal(0, Cli("modules", "--mode", "config").Code);
        Assert.Equal(0, Cli("modules", "--mode=final").Code);
        Assert.Equal(1, Cli("modules", "--mode", "bogus").Code);

        Assert.Equal("status: done", Cli("status").Out.Trim());
        var longStatus = Cli("status", "--long").Out;
        Assert.Contains("datasource: NoCloud", longStatus);
        Assert.Contains("\"status\": \"done\"", Cli("status", "--format", "json").Out);

        Assert.Equal("iid-1", Cli("query", "v1.instance_id").Out.Trim());
        Assert.Equal("web01", Cli("query", "ds.meta_data.local_hostname").Out.Trim());
        Assert.Contains("\"v1\"", Cli("query", "--all").Out);
        Assert.Equal(1, Cli("query", "v1.nope").Code);

        Assert.Equal(0, Cli("schema", "--system").Code);
        var good = _env.File_("good.yaml");
        File.WriteAllText(good, "#cloud-config\nhostname: a\napt: {}\n");
        var ok = Cli("schema", "--config-file", good);
        Assert.Equal(0, ok.Code);
        Assert.Contains("warning: apt: not supported on Windows", ok.Out);
        Assert.Contains("Valid cloud-config", ok.Out);
        var bad = _env.File_("bad.yaml");
        File.WriteAllText(bad, "#cloud-config\nruncmd: nope\n");
        Assert.Equal(1, Cli("schema", "-c", bad).Code);
        Assert.Equal(1, Cli("schema", "-c", _env.File_("missing.yaml")).Code);
    }

    [Fact]
    public void Cli_misc_commands()
    {
        Assert.Contains(CloudInitVersion.Value, Cli("version").Out);
        Assert.Equal(1, Cli("frobnicate").Code);
        Assert.Equal(1, Cli("single").Code);
        Assert.Equal(1, Program.Run(Array.Empty<string>(), new StringWriter(), new StringWriter()));
        Assert.Equal(0, Program.Run(new[] { "--help" }, new StringWriter(), new StringWriter()));

        _env.Seed("#cloud-config\npreserve_hostname: true\n");
        Assert.Equal(0, Cli("run").Code);
        var zip = _env.File_("logs.zip");
        Assert.Equal(0, Cli("collect-logs", "--output", zip).Code);
        using (var z = System.IO.Compression.ZipFile.OpenRead(zip))
        {
            Assert.Contains(z.Entries, x => x.FullName == "data/status.json");
            Assert.DoesNotContain(z.Entries, x => x.FullName.Contains("instance"));
        }
        Assert.Equal(0, Cli("clean", "--logs").Code);
        Assert.False(Directory.Exists(_env.Paths.InstancesDir));
        if (!OperatingSystem.IsWindows()) Assert.Equal(1, Cli("service", "install").Code);
    }

    [Fact]
    public void Default_cloud_cfg_template_is_valid_yaml()
    {
        Assert.Empty(YamlUtil.LoadMap(Program.DefaultCloudCfg));
    }
}
