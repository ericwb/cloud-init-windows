using CloudInit.Os;

namespace CloudInit.Tests;

public class WindowsOsTests
{
    readonly FakeRunner _run = new();
    readonly MemoryLog _log = new();
    WindowsOs Os => new(_run, _log);

    [Fact]
    public void Passwords_travel_in_the_environment_not_the_command_line()
    {
        Os.CreateUser("ops", "S3cret!pw", "Ops User", "desc");
        var call = Assert.Single(_run.Calls);
        Assert.Equal("powershell.exe", call.File);
        Assert.Equal("S3cret!pw", call.Env!["CLOUDINIT_SECRET"]);
        Assert.DoesNotContain("S3cret", call.Script);
        Assert.Contains("New-LocalUser -Name 'ops' -Password $pw", call.Script);
        Assert.Contains("-FullName 'Ops User'", call.Script);
    }

    [Fact]
    public void Quotes_in_values_are_escaped()
    {
        Os.CreateGroup("it's");
        Assert.Contains("New-LocalGroup -Name 'it''s'", _run.Scripts.Single());
    }

    [Fact]
    public void Builtin_groups_are_addressed_by_sid()
    {
        Os.AddUserToGroup("ops", "Administrators");
        Os.AddUserToGroup("ops", "sudo");
        Os.AddUserToGroup("ops", "docker-users");
        var s = _run.Scripts.ToList();
        Assert.Contains("Add-LocalGroupMember -SID 'S-1-5-32-544' -Member 'ops'", s[0]);
        Assert.Contains("-SID 'S-1-5-32-544'", s[1]);
        Assert.Contains("Add-LocalGroupMember -Name 'docker-users' -Member 'ops'", s[2]);
    }

    [Fact]
    public void SetHostname_reports_reboot_and_sets_dns_suffix()
    {
        _run.Handler = _ => new CommandResult(0, "reboot\r\n", "");
        Assert.True(Os.SetHostname("web01", "example.com"));
        var script = _run.Scripts.Single();
        Assert.Contains("Rename-Computer -NewName $new -Force", script);
        Assert.Contains("'NV Domain'", script);
        _run.Handler = _ => new CommandResult(0, "unchanged\r\n", "");
        Assert.False(Os.SetHostname("web01", null));
    }

    [Fact]
    public void Failures_become_exceptions_with_the_error_text()
    {
        _run.Handler = _ => new CommandResult(1, "", "Access is denied.\nmore\n");
        var e = Assert.Throws<OsException>(() => Os.SetUserEnabled("ops", false));
        Assert.Contains("Access is denied.", e.Message);
    }

    [Fact]
    public void Plain_tools_get_plain_arguments()
    {
        var os = Os;
        os.SetTimezone("W. Europe Standard Time");
        os.Shutdown(PowerAction.Reboot, 5, "bye");
        os.ImportCaCertificate("/tmp/ca.crt");
        os.ConfigureNtp(new[] { "time1.example.com", "time2.example.com" }, true);
        var lines = _run.Lines.ToList();
        Assert.Contains("tzutil.exe /s W. Europe Standard Time", lines);
        Assert.Contains("shutdown.exe /r /f /t 5 /c bye", lines);
        Assert.Contains("certutil.exe -addstore -f Root /tmp/ca.crt", lines);
        Assert.Contains(lines, l => l.StartsWith("w32tm.exe /config /manualpeerlist:time1.example.com,0x8 time2.example.com,0x8 /syncfromflags:manual"));
    }

    [Fact]
    public void Disk_scripts()
    {
        _run.Handler = _ => new CommandResult(0, "created\n", "");
        Assert.True(Os.SetupDisk(1, "gpt", new[] { 50, 50 }, overwrite: true));
        var setup = _run.Scripts.Last();
        Assert.Contains("Initialize-Disk -Number $n -PartitionStyle GPT", setup);
        Assert.Contains("$usable * 50 / 100", setup);
        Assert.Contains("New-Partition -DiskNumber $n -UseMaximumSize", setup);
        Assert.Contains("-not $true", setup);

        _run.Handler = _ => new CommandResult(0, "formatted\n", "");
        Assert.True(Os.FormatVolume(new VolumeRef(1, 2), "NTFS", "data", overwrite: false));
        var fmt = _run.Scripts.Last();
        Assert.Contains("Get-Partition -DiskNumber 1", fmt);
        Assert.Contains("[1]", fmt);
        Assert.Contains("Format-Volume -FileSystem NTFS -Confirm:$false -Force -NewFileSystemLabel 'data'", fmt);

        _run.Handler = null;
        Os.MountVolume(new VolumeRef(Label: "data"), "D:");
        Assert.Contains("Set-Partition -NewDriveLetter 'D'", _run.Scripts.Last());
        Os.MountVolume(new VolumeRef(1, 1), @"C:\mnt\data");
        Assert.Contains("Add-PartitionAccessPath -AccessPath $path", _run.Scripts.Last());
    }

    [Fact]
    public void Acl_commands_use_sids()
    {
        Os.RestrictToAdmins("/nonexistent/file");
        Assert.Equal("icacls.exe /nonexistent/file /inheritance:r /grant *S-1-5-18:F /grant *S-1-5-32-544:F", _run.Lines.Single());
    }
}
