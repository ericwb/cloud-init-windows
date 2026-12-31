using System.Text.RegularExpressions;
using CloudInit.Os;

namespace CloudInit.Modules;

public static class DiskNames
{
    static readonly Regex Windows = new(@"^(?:\\\\\.\\physicaldrive|disk\s*)?(\d+)(?:[.:](\d+))?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex LinuxSd = new(@"^/dev/(?:sd|vd|xvd|hd)([a-z])(\d+)?$", RegexOptions.Compiled);
    static readonly Regex LinuxNvme = new(@"^/dev/nvme(\d+)n\d+(?:p(\d+))?$", RegexOptions.Compiled);

    /// <summary>
    /// Understands "1", "disk1", "disk1.2", "\\.\PhysicalDrive1", "LABEL=data", "D:" and, as a convenience,
    /// Linux names by position: /dev/sdb is disk 1, /dev/sdb1 its first partition.
    /// </summary>
    public static VolumeRef? Parse(string? device)
    {
        if (string.IsNullOrWhiteSpace(device)) return null;
        var d = device.Trim();
        if (d.StartsWith("LABEL=", StringComparison.OrdinalIgnoreCase)) return new VolumeRef(Label: d[6..]);
        if (Regex.IsMatch(d, @"^[A-Za-z]:\\?$")) return new VolumeRef(DriveLetter: d[..1].ToUpperInvariant());
        var m = Windows.Match(d);
        if (m.Success) return new VolumeRef(int.Parse(m.Groups[1].Value), m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : null);
        m = LinuxSd.Match(d);
        if (m.Success) return new VolumeRef(m.Groups[1].Value[0] - 'a', m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : null);
        m = LinuxNvme.Match(d);
        if (m.Success) return new VolumeRef(int.Parse(m.Groups[1].Value), m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : null);
        return null;
    }
}

/// <summary>growpart and resize_rootfs in one step: Windows grows the partition and filesystem together.</summary>
public sealed class GrowpartModule : ModuleBase
{
    public override string Name => "growpart";
    public override Frequency Frequency => Frequency.PerBoot;

    public override void Run(ModuleContext ctx)
    {
        var cfg = ctx.Config.GetDict("growpart") ?? new Map();
        var mode = cfg.Get("mode");
        if (mode is false || Cfg.Str(mode)?.ToLowerInvariant() == "off") return;
        var devices = cfg.Has("devices") ? Cfg.StrList(cfg.Get("devices")) : new List<string> { "/" };
        var system = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:").TrimEnd(':');
        foreach (var dev in devices)
        {
            var letter = dev == "/" ? system : DiskNames.Parse(dev)?.DriveLetter;
            if (letter == null) { ctx.Log.Warn($"growpart: '{dev}' is not a drive letter, skipping"); continue; }
            if (ctx.Os.ExtendVolume(letter)) ctx.Log.Info($"growpart: extended {letter}:");
        }
    }
}

public sealed class DiskSetupModule : ModuleBase
{
    public override string Name => "disk_setup";
    public override IReadOnlyList<string> ConfigKeys => new[] { "disk_setup", "fs_setup" };
    static readonly string[] WindowsFs = { "ntfs", "refs", "fat32", "exfat", "fat" };

    public override void Run(ModuleContext ctx)
    {
        var errors = new List<string>();
        foreach (var kv in ctx.Config.GetDict("disk_setup") ?? new Map())
        {
            if (kv.Value is not Map d) continue;
            var target = DiskNames.Parse(kv.Key);
            if (target?.Disk == null) { ctx.Log.Warn($"disk_setup: cannot map '{kv.Key}' to a disk number, skipping"); continue; }
            var layout = d.Get("layout");
            if (layout is false) continue;
            List<int>? percents = null;
            if (layout is List<object?> l)
                percents = l.Select(x => (int)(Cfg.Int(x is List<object?> pair && pair.Count > 0 ? pair[0] : x) ?? 0)).Where(p => p > 0).ToList();
            try
            {
                var done = ctx.Os.SetupDisk(target.Disk.Value, d.GetStr("table_type") ?? "gpt", percents, d.GetBool("overwrite", false));
                ctx.Log.Info($"disk_setup: disk {target.Disk} {(done ? "partitioned" : "already partitioned, left alone")}");
            }
            catch (OsException e) { errors.Add($"disk {target.Disk}: {e.Message}"); }
        }

        foreach (var item in ctx.Config.GetList("fs_setup") ?? new List<object?>())
        {
            if (item is not Map f) continue;
            var fs = (f.GetStr("filesystem") ?? "ntfs").ToLowerInvariant();
            if (!WindowsFs.Contains(fs)) { ctx.Log.Warn($"fs_setup: filesystem '{fs}' is not available on Windows, skipping"); continue; }
            var target = DiskNames.Parse(f.GetStr("device"));
            if (target == null) { ctx.Log.Warn($"fs_setup: cannot map device '{f.GetStr("device")}', skipping"); continue; }
            if (target.Disk != null && target.Partition == null)
                target = target with { Partition = (int?)Cfg.Int(f.Get("partition")) ?? 1 };
            try
            {
                var done = ctx.Os.FormatVolume(target, fs.ToUpperInvariant(), f.GetStr("label"), f.GetBool("overwrite", false));
                ctx.Log.Info($"fs_setup: {target} {(done ? "formatted as " + fs : "already has a filesystem, left alone")}");
            }
            catch (OsException e) { errors.Add($"{target}: {e.Message}"); }
        }
        if (errors.Count > 0) throw new ModuleException(string.Join("; ", errors));
    }
}

/// <summary>mounts assigns drive letters or folder mount points; swap configures the page file.</summary>
public sealed class MountsModule : ModuleBase
{
    public override string Name => "mounts";
    public override IReadOnlyList<string> ConfigKeys => new[] { "mounts", "swap" };

    public static long? ParseSizeMb(string? size)
    {
        if (string.IsNullOrWhiteSpace(size)) return null;
        var m = Regex.Match(size.Trim(), @"^(\d+)\s*([KMGT]?)i?B?$", RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        var n = long.Parse(m.Groups[1].Value);
        return m.Groups[2].Value.ToUpperInvariant() switch
        {
            "K" => n / 1024, "M" => n, "G" => n * 1024, "T" => n * 1024 * 1024, _ => n / (1024 * 1024),
        };
    }

    public override void Run(ModuleContext ctx)
    {
        var errors = new List<string>();
        foreach (var item in ctx.Config.GetList("mounts") ?? new List<object?>())
        {
            if (item is not List<object?> m || m.Count < 2) continue;
            var device = Cfg.Str(m[0]);
            var point = Cfg.Str(m[1]);
            if (point == null || point.Equals("none", StringComparison.OrdinalIgnoreCase)) continue;
            if (device == "swap" || (m.Count > 2 && Cfg.Str(m[2]) == "swap")) continue;
            var target = DiskNames.Parse(device);
            if (target == null) { ctx.Log.Warn($"mounts: cannot map device '{device}', skipping"); continue; }
            if (target.Disk != null && target.Partition == null) target = target with { Partition = 1 };
            try
            {
                ctx.Os.MountVolume(target, point);
                ctx.Log.Info($"mounts: {target} mounted at {point}");
            }
            catch (OsException e) { errors.Add($"{target}: {e.Message}"); }
        }

        if (ctx.Config.GetDict("swap") is { } swap)
        {
            var size = swap.GetStr("size");
            if (size != null && !size.Equals("auto", StringComparison.OrdinalIgnoreCase) && ParseSizeMb(size) is { } mb && mb > 0)
            {
                var file = swap.GetStr("filename");
                if (file == null || file.StartsWith('/'))
                    file = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:") + @"\pagefile.sys";
                var max = ParseSizeMb(swap.GetStr("maxsize")) ?? mb;
                try { ctx.Os.SetPageFile(file, mb, Math.Max(max, mb)); ctx.Log.Info($"swap: page file {file} set to {mb} MB; it takes effect after the next reboot"); }
                catch (OsException e) { errors.Add("swap: " + e.Message); }
            }
        }
        if (errors.Count > 0) throw new ModuleException(string.Join("; ", errors));
    }
}
