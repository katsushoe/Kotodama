# Installer

Build the self-contained Windows x64 tray application and per-user MSI with WiX Toolset 5:

```powershell
dotnet publish src/Kotodama.Tray/Kotodama.Tray.csproj -c Release -r win-x64 --self-contained true -o artifacts/publish/user-win-x64
$publishDir = (Resolve-Path artifacts/publish/user-win-x64).Path
.tools/wix build installer/Package.wxs -arch x64 -d ProductVersion=0.24.0 -d PublishDir=$publishDir -o artifacts/release/Kotodama-0.24.0-user-x64.msi
```

The per-user MSI installs to `C:\Kotodama` (or the `INSTALLFOLDER` passed to msiexec, recorded under `HKCU\Software\Akatsukisoft\Kotodama`), registers a Task Scheduler logon task for the tray application,
and updates the user's PATH and AI client registrations. It does not register a Windows service.
After an interactive (non-`/qn`) install, upgrade or repair it starts the tray from the client UI sequence (skipping the immediate update check); pass `KOTODAMA_START_TRAY=0` to suppress this. Silent installs do not start it, because the execute sequence runs in the Windows Installer service where the tray cannot reach the user's desktop.
The tray's startup updater passes `KOTODAMA_START_TRAY=0` because it restarts the tray itself.
The canonical `config\kotodama.json` is created only when absent and preserved during upgrades and uninstall.
Initial folder permission provisioning and migration from the legacy per-machine MSI require
`Initialize-UserInstall.ps1` with administrator privileges. Later MSI updates run without elevation.
See [installation](../INSTALLATION.ja.md) and [ADR-0002](../docs/decisions/ADR-0002-user-tray.ja.md).
