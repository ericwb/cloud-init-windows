# cloud-init for Windows

A port of [cloud-init](https://cloud-init.io) to Windows, written in C# on .NET 11. It reads the same
metadata sources and the same `#cloud-config` user-data as cloud-init on Linux, and applies as much of
it as has a Windows meaning. It ships as one self-contained `cloud-init.exe` that runs as a Windows
service on every boot.

> **Status: not yet run on Windows.** Everything here is covered by unit tests that run on any OS with
> the operating system faked (105 tests). The PowerShell and command lines it issues on a real machine
> have been reviewed but never executed. Treat the first run on a Windows VM as the real test.

## Build

Needs the .NET 11 SDK. Works from macOS, Linux or Windows.

```sh
./build.sh          # runs the tests, then writes dist/win-x64 and dist/win-arm64
dotnet test         # tests only
```

Each `dist/<arch>` folder holds `cloud-init.exe`, `install.ps1` and a sample `Unattend.xml`.

## Install into a template

On the template VM, from an elevated PowerShell prompt in the folder with the three files:

```powershell
.\install.ps1                 # add -InstallOpenSsh to also install OpenSSH Server
cloud-init clean --logs
sysprep /generalize /oobe /shutdown /unattend:Unattend.xml
```

`install.ps1` copies the executable to `C:\Program Files\cloud-init`, adds it to `PATH` and registers
the `cloud-init` service (automatic start, LocalSystem). The service waits for Windows Setup
(sysprep specialize and OOBE) to finish before it touches the machine.

## How a boot runs

The service runs four stages in order, as upstream does:

| Stage | What happens |
|---|---|
| local | Looks for a datasource that needs no network (NoCloud, ConfigDrive, VMware) and applies its network config. |
| network | Queries metadata services if nothing was found locally, processes vendor-data and user-data, runs boothooks and the `cloud_init_modules`. |
| config | Runs the `cloud_config_modules`. |
| final | Runs the `cloud_final_modules`: packages, user scripts, `runcmd`, `power_state`. |

Modules run once per instance, once ever, or on every boot, tracked by marker files exactly like
upstream semaphores. A new instance ID starts everything over.

If a module needs a reboot (a computer rename, a package that asks for one, a script that exits with
1001), the machine reboots after the current stage and the remaining stages run on the next boot.
At most three such reboots are made per instance. Set `system_info.allow_reboot: false` to forbid them.

## Datasources

Tried in this order; override with `datasource_list` in `cloud.cfg`. Listing exactly one forces it and
skips platform detection.

| Name | Source |
|---|---|
| `NoCloud` | `seed\nocloud\` under the state directory, a volume labelled `cidata`, or a seed URL (`seedfrom`, or `ds=nocloud;s=URL` in the SMBIOS serial number) |
| `ConfigDrive` | OpenStack config drive, a volume labelled `config-2` |
| `VMware` | `guestinfo.metadata`, `guestinfo.userdata`, `guestinfo.vendordata` (with `.encoding` of `base64` or `gzip+base64`) through VMware Tools; falls back to OVF environment properties |
| `OpenStack` | Metadata service at `169.254.169.254/openstack/latest` |
| `Azure` | Instance metadata service; custom data from `C:\AzureData\CustomData.bin`, else IMDS `userData` |
| `GCE` | Google metadata server, including project and instance SSH keys |
| `Ec2` | IMDSv2 with a v1 fallback |
| `None` | No datasource; only `cloud.cfg` applies |

Network datasources are only probed when SMBIOS identifies the platform (or cannot be read at all), so
an AWS VM never waits on the Azure endpoint.

For vSphere, set these on the VM (base64 shown):

```
guestinfo.metadata          = <base64 of meta-data YAML: instance-id, local-hostname, network>
guestinfo.metadata.encoding = base64
guestinfo.userdata          = <base64 of user-data>
guestinfo.userdata.encoding = base64
```

## User-data formats

| Format | Support |
|---|---|
| `#cloud-config` | Yes |
| MIME multipart, including `X-Merge-Type` | Yes |
| `#cloud-config-archive` | Yes |
| `#include`, `#include-once` | Yes (http, https, file) |
| gzip-compressed data | Yes |
| `#cloud-boothook` | Yes, runs on every boot |
| `#ps1`, `#ps1_sysnative`, `#ps1_x86` | Yes, PowerShell (`_x86` uses 32-bit PowerShell) |
| `rem cmd` | Yes, batch |
| `#!` scripts | By interpreter: `pwsh`/`powershell`, `python`, `cmd`; `bash`/`sh` if `bash.exe` is installed |
| `<powershell>` / `<script>` / `<persist>` | Yes, the EC2Launch style |
| `## template: jinja` | Variable substitution only (`{{ v1.local_hostname }}`); no control statements |
| `merge_how` / `merge_type` | `list(append\|prepend\|no_replace)`, `dict(replace\|recurse_array\|recurse_str\|allow_delete)`, `str(append)` |
| `#part-handler`, `#upstart-job` | No |

## cloud-config keys

| Keys | On Windows |
|---|---|
| `hostname`, `fqdn`, `preserve_hostname` | Renames the computer (15-character limit, truncated with a warning) and sets the primary DNS suffix. Needs a reboot, which is made automatically. |
| `manage_etc_hosts` | Maintains a marked block in `drivers\etc\hosts`. |
| `users`, `user`, `groups` | Local users and groups. `sudo` or the `Administrators` group grants admin rights. `plain_text_passwd`, `gecos`, `groups`, `primary_group`, `expiredate`, `ssh_authorized_keys`, `ssh_import_id` (`gh:`, `lp:`) work. A user without a password gets a random one that is not recorded. |
| `password`, `chpasswd` | Plain-text and `RANDOM` passwords; random ones are written to the output log. `expire` defaults to true as upstream, which forces a change at next logon. |
| `ssh_authorized_keys`, `ssh_keys`, `ssh_deletekeys`, `ssh_genkeytypes`, `ssh_pwauth`, `allow_public_ssh_keys` | Windows OpenSSH. Administrators' keys go to `%ProgramData%\ssh\administrators_authorized_keys`, other users' to their profile. |
| `write_files` | All encodings, `append`, `defer`, `source`. `owner` and `permissions` are ignored. Paths may use `%VAR%`. |
| `bootcmd`, `runcmd` | Strings are batch lines by default; lists are argument vectors. Set `system_info.shell: powershell` to make strings PowerShell. |
| `timezone` | IANA names are mapped to Windows time zones; Windows names also work. |
| `ntp` | Configures the Windows Time service with `servers` and `pools`. |
| `locale`, `keyboard` | System locale and input language. |
| `ca_certs` | `trusted` certificates go into the machine Root store. `remove_defaults` is refused. |
| `manage_resolv_conf`, `resolv_conf` | DNS servers on all connected adapters and the DNS suffix search list. |
| `growpart` | Extends the partition and filesystem together; `/` means the system drive. Runs every boot. |
| `disk_setup`, `fs_setup`, `mounts` | Partition, format (NTFS, ReFS, FAT32, exFAT) and assign drive letters or folder mount points. |
| `swap` | Sets the page file size. |
| `packages`, `package_update`, `package_upgrade`, `package_reboot_if_required` | Chocolatey or winget, whichever is installed. Per-manager lists work: `- winget: [Git.Git]`. |
| `phone_home`, `final_message`, `power_state` | As upstream. |
| network config v1 and v2, OpenStack `network_data.json` | Physical NICs matched by MAC or name: static and DHCP addresses, gateways, routes, DNS, MTU, rename. Bonds, bridges and VLANs are not supported. |
| `apt`, `yum_repos`, `snap`, `puppet`, `chef`, `ansible` and other Linux-only keys | Ignored with one warning naming them. |

`cloud-init schema --config-file FILE` reports unknown keys, Linux-only keys and wrong value types.

### Differences from Linux worth knowing

- **Disks are named by number.** Use `disk1`, `disk1.2`, `LABEL=data` or `D:`. Linux names are accepted
  by position (`/dev/sdb` is disk 1) so existing configs keep working.
- **Hashed passwords cannot be applied.** `passwd` and `hashed_passwd` are skipped with a warning.
- **Device and file ownership** (`owner`, `permissions`, `uid`, `shell`, `homedir`) have no equivalent.
- **Script exit code 1001** asks for a reboot, the same convention as Cloudbase-Init.
- **Windows extension:** `ssh: {install_server: true}` installs the OpenSSH Server capability.
- **With no datasource and no `users` key**, the default user (`Admin`, an administrator with an
  unrecorded random password) is still created, as upstream creates its default user. Put `users: []`
  in `cloud.cfg` to prevent that.

## Files

Everything lives under `C:\ProgramData\cloud-init` (override with `--root` or `CLOUD_INIT_ROOT`). The
directory is restricted to administrators and SYSTEM because it holds user-data.

| Path | Purpose |
|---|---|
| `cloud.cfg`, `cloud.cfg.d\*.cfg` | System configuration, merged under vendor-data and user-data |
| `seed\nocloud\` | NoCloud seed files |
| `scripts\per-boot`, `per-instance`, `per-once` | Drop-in scripts |
| `instances\<id>\` | Merged config, user scripts (including generated per-boot scripts) and run-once markers for an instance |
| `data\status.json`, `result.json`, `instance-data.json` | Status and instance data |
| `log\cloud-init.log`, `cloud-init-output.log` | Agent log and script output |
| `cloud-init.disabled` | Create this file to switch the agent off |

On upgrade, check `scripts\per-boot` for scripts left by earlier user-data.
Move obsolete scripts out of this directory before booting a reused image.
Earlier builds mixed them with local drop-ins, so the agent cannot safely remove them automatically.

## Commands

```
cloud-init status [--wait] [--long] [--format json]
cloud-init query [--all] [KEY]             e.g. cloud-init query v1.instance_id
cloud-init schema --config-file FILE       or --system for the merged config
cloud-init init [--local]
cloud-init modules --mode init|config|final
cloud-init run                             every stage, as the service does
cloud-init single --name MODULE            re-run one module
cloud-init clean [--logs] [--seed] [--reboot]
cloud-init collect-logs [--output FILE]
cloud-init service install|uninstall|run
```

## Known gaps

- Not yet exercised on a real Windows machine (see the status note above).
- Time zone mapping relies on ICU, which Windows Server 2016 lacks; use Windows time zone names there.
- Azure: the agent reads metadata but does not report "ready" to the Azure fabric; the Azure guest
  agent still has to do that.
- No part handlers, no jinja control flow, no bonds, bridges or VLANs.
- Windows-specific settings that upstream has no key for (WinRM, RDP, licensing, domain join) are not
  modelled; do them from `runcmd` or a `#ps1` script.

## Layout

```
src/CloudInit.Core   datasources, user-data processing, modules, stage engine
src/CloudInit.Cli    command line and Windows service host (builds cloud-init.exe)
tests/CloudInit.Tests
packaging/           install.ps1, sample Unattend.xml
examples/            sample user-data
```
