using CloudInit.Net;

namespace CloudInit.Os;

public enum PowerAction { Reboot, PowerOff }

/// <summary>Identifies a volume by disk and partition, by label, or by drive letter.</summary>
public sealed record VolumeRef(int? Disk = null, int? Partition = null, string? Label = null, string? DriveLetter = null)
{
    public override string ToString() =>
        Label != null ? "LABEL=" + Label : DriveLetter != null ? DriveLetter + ":" : $"disk{Disk}" + (Partition is { } p ? "." + p : "");
}

/// <summary>Everything the modules need from the operating system. Faked in tests.</summary>
public interface IOperatingSystem
{
    string GetHostname();
    /// <summary>Sets the computer name and optional primary DNS suffix. Returns true when a reboot is needed.</summary>
    bool SetHostname(string hostname, string? domain);
    string HostsFilePath { get; }

    bool UserExists(string name);
    void CreateUser(string name, string password, string? fullName, string? description);
    void SetUserPassword(string name, string password);
    void ExpireUserPassword(string name);
    void SetUserEnabled(string name, bool enabled);
    void SetUserExpiry(string name, DateTime expires);
    bool GroupExists(string name);
    void CreateGroup(string name);
    void AddUserToGroup(string user, string group);
    bool IsAdministrator(string user);
    /// <summary>Creates the user's profile if needed and returns its directory.</summary>
    string EnsureUserProfile(string user);

    string SshConfigDir { get; }
    void RestrictToAdmins(string path);
    void RestrictToUser(string path, string user);
    bool ServiceExists(string name);
    void RestartService(string name);
    void InstallOpenSshServer();

    void SetTimezone(string windowsTimeZoneId);
    void ConfigureNtp(IReadOnlyList<string> servers, bool enabled);
    void SetLocale(string locale);
    void SetKeyboardLayout(string languageTag);
    void ImportCaCertificate(string pemPath);

    bool CommandExists(string name);
    bool IsRebootPending();
    /// <summary>True while Windows Setup (sysprep specialize or OOBE) is still running.</summary>
    bool IsSetupInProgress();

    /// <summary>Grows the partition behind a drive letter to the maximum size. Returns true if it grew.</summary>
    bool ExtendVolume(string driveLetter);
    /// <summary>Partitions a disk. Layout is a list of percentages, or null for one full-size partition. Returns false if skipped.</summary>
    bool SetupDisk(int disk, string tableType, IReadOnlyList<int>? layout, bool overwrite);
    /// <summary>Formats a volume. Returns false when an existing filesystem was kept.</summary>
    bool FormatVolume(VolumeRef volume, string fileSystem, string? label, bool overwrite);
    void MountVolume(VolumeRef volume, string mountPoint);
    void SetPageFile(string path, long initialMb, long maximumMb);

    void ApplyNetwork(NetworkState state);
    void SetDns(IReadOnlyList<string> nameservers, IReadOnlyList<string> searchDomains);

    void Shutdown(PowerAction action, int delaySeconds, string? message);
}

public sealed class OsException : Exception
{
    public OsException(string message) : base(message) { }
}
