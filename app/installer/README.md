# Windows installer

Builds `riparr.msi`, which installs Riparr to `Program Files\Riparr` and runs it as the `Riparr`
Windows service. Releases build it in `.github/workflows/release.yml`. To build it yourself on
Windows:

```powershell
dotnet publish app/src/Riparr.Web -c Release -r win-x64 --self-contained -o publish/win-x64
dotnet build app/installer/Riparr.Installer.wixproj -c Release -p:AppDir=$PWD/publish/win-x64 -p:Version=0.1.0
```

What it does:

- Installs the service as LocalSystem, starts it, and sets it to start with Windows. If it fails,
  Windows restarts it after 60 seconds. The failure count resets after a day.
- Listens on `http://0.0.0.0:5039`. Pick another port with `msiexec /i riparr.msi PORT=5050`.
  Upgrades go back to 5039 unless you pass `PORT` again.
- Opens that port in Windows Firewall for private networks.
- Adds a Riparr shortcut to the Start menu that opens the page.
- Runs as LocalSystem, which can't see mapped drive letters and reaches NAS shares as a guest.
  Library folders need UNC paths. For shares that need a login, set the service's Log On account
  to a real user.
- Keeps settings and history in `C:\ProgramData\Riparr\data`. Uninstalling leaves that folder alone.
- Startup-only settings (`Riparr:Agents:Enabled`, `Riparr:Drives:Local`, `Riparr:Mock:*`) go in
  `C:\ProgramData\Riparr\data\appsettings.json`, which the MSI never installs or removes. Restart
  the service after editing it. To turn on agents:

  ```json
  { "Riparr": { "Agents": { "Enabled": true } } }
  ```

  That file ranks above the shipped `appsettings.json` and below the settings database and
  environment variables. Every Riparr install reads `<DataPath>/appsettings.json` the same way.

Keep `UpgradeCode` in `Package.wxs` the same forever. A newer MSI uses it to replace the old install.
Installing the same version again replaces it rather than adding a second copy. An older version is
refused.
