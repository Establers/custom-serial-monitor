# Portable Deployment

Serial Monitor supports folder deployment on Windows PCs where company policy
allows portable applications.

## Build Type

- Unpackaged WinUI 3 app
- Folder/zip distribution
- Self-contained .NET publish
- Windows App SDK self-contained publish
- x64 runtime
- No MSIX
- No installer required
- No admin rights required

MSIX is intentionally not used because target company PCs may block MSIX
installation.

An optional normal `.exe` installer can also be built from this portable output
with Inno Setup. See [Installer Deployment](installer_deployment.md). Both formats
include the same app and runtime. If either is blocked, stop and contact your
security team. See the [v1.7.5 security review](security-v1.7.5.md).

## Publish Command

Use the helper script from the repository root:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\publish_portable.ps1
```

The script publishes with these important properties:

```powershell
-p:WindowsPackageType=None
-p:SelfContained=true
-p:WindowsAppSDKSelfContained=true
-p:RuntimeIdentifier=win-x64
-p:PublishSingleFile=false
```

If `RuntimeIdentifier=win-x64` fails, the script retries with
`RuntimeIdentifierOverride=win-x64`.

## Output

The script creates:

- `release\SerialMonitorPortable`
- `release\SerialMonitorPortable_yyyyMMdd_HHmm.zip`
- `release\SerialMonitorPortable.zip` and its `.sha256` checksum (fixed download name)
- `release\SerialMonitorPortable\README_PORTABLE.txt`
- `release\SerialMonitorPortable\agent-plugin` (local plugin marketplace and complete plugin source)
- `release\SerialMonitorPlugin.zip` and its `.sha256` checksum (plugin source without app binaries)
- `release\SerialMonitorSkills.zip` and its `.sha256` checksum (legacy standalone skill)

Register the portable folder's `agent-plugin` as a local marketplace in the selected
AI host. Keep it beside `tools\serialctl.exe`; moving only the plugin or only the EXE
loses that nearby-path relationship. A separately downloaded plugin ZIP or published
Git marketplace can also use the application, with `SERIAL_MONITOR_CLI` when needed.
See [plugin installation and updates](agent_plugins.md). Build the plugin ZIP without
publishing the application with:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\package_agent_plugin.ps1
```

The program installer/portable publisher updates the local plugin source, not AI
client caches or personal settings. Apply it through the host's reload/restart.
The legacy [standalone skill installer](agent_skills.md) remains available with:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\package_agent_skill.ps1
```

The portable folder must include `SerialMonitor.WinUI.exe`, runtime DLLs,
Windows App SDK files, local `Assets\xterm` files, local `Assets\context`
files, and bundled `Assets\FunBackgrounds` files. Keep the full folder together
when copying to another PC.

The xterm assets include the bundled JetBrains Mono Regular/Bold WOFF2 files,
their third-party notice, and the SIL Open Font License at
`Assets\xterm\fonts\OFL.txt`. The font is loaded locally and is not installed on
the target PC.

## Running On Another PC

1. Copy the zip to the target PC.
2. Unzip it.
3. Run `SerialMonitor.WinUI.exe` from the extracted folder.
4. Do not run the app from inside the zip.
5. Do not move individual DLLs or `Assets` folders away from the exe.

Logs and profiles remain user-local:

- Logs: `%LOCALAPPDATA%\SerialMonitor\logs`
- Default profile: `%LOCALAPPDATA%\SerialMonitor\profiles\default.json`
- Runtime diagnostics:
  `%LOCALAPPDATA%\SerialMonitor\diagnostics\instance-<pid>-<launch-id>\last_runtime_error.txt`

Each launch creates a separate `instance-*` diagnostics folder. Check its
`last_startup.txt` to identify the launch by startup time; `last_runtime_error.txt`
exists only after a runtime error. Root-level diagnostics `.txt` files are legacy
records and are not updated by this version.

## Target PC Notes

WebView2 Runtime may still be required on the target PC for the xterm log view.
Many Windows 10/11 systems already have it through
Microsoft Edge, but company images vary.

If the app does not start, check:

- Windows version
- Microsoft Edge WebView2 Runtime availability
- company security blocking copied `.exe` or `.dll` files
- missing files because the folder was copied incompletely
- antivirus quarantine of runtime or asset files

## Verification Checklist

- [ ] `release\SerialMonitorPortable` exists.
- [ ] `release\SerialMonitorPortable\SerialMonitor.WinUI.exe` exists.
- [ ] `release\SerialMonitorPortable\tools\serialctl.exe` and `agent-plugin\.claude-plugin\marketplace.json` exist.
- [ ] `release\SerialMonitorPlugin.zip` and its checksum exist without app binaries or machine-specific settings.
- [ ] `release\SerialMonitorPortable\Assets\xterm\index.html` exists.
- [ ] `release\SerialMonitorPortable\Assets\xterm\fonts\JetBrainsMono-Regular.woff2` exists.
- [ ] `release\SerialMonitorPortable\Assets\xterm\fonts\JetBrainsMono-Bold.woff2` exists.
- [ ] `release\SerialMonitorPortable\Assets\xterm\fonts\OFL.txt` exists.
- [ ] `release\SerialMonitorPortable\Assets\context\index.html` exists.
- [ ] `release\SerialMonitorPortable\Assets\FunBackgrounds\default_cute_bg.jpg` exists.
- [ ] `release\SerialMonitorPortable_yyyyMMdd_HHmm.zip` exists.
- [ ] No `.msix`, `.msixbundle`, `.appx`, or `.appxbundle` file is produced.
- [ ] App starts from the release folder.
- [ ] xterm log view loads.
- [ ] Settings/Profile works.
- [ ] MOCK connect works.
- [ ] Logs are written under `%LOCALAPPDATA%\SerialMonitor\logs`.
