---
title: Install
---

# Overview
LANCommander supports the use of install scripts for handling anything after the download and extraction of a game by the launcher or SDK. Common uses for install scripts include importing registry keys, updating configs, and templating file structures. Like all client-side scripts with LANCommander, these are PowerShell scripts that are executed post-extraction using the built in runtime.

Here are some examples of some post-install automation you may want to consider:
- Import/create registry keys necessary for game execution
- Automatic detection of the primary display's resolution to update the game's graphics config
- Scaffolding game files structures (profile directories required by the game)
- Automatic installation of dependencies

## Variables
When an install script is executed, the following variables are available within the runtime:

|           Name            |                  Type                   |                          Description                          | Applicable To           |
|:-------------------------:|:---------------------------------------:|:-------------------------------------------------------------:|-------------------------|
| `$InstallDirectory`         | `string`                                  | The install directory the game archive has been extracted to  | Games                   |
| `$GameManifest`             | `LANCommander.SDK.GameManifest`           | The game manifest containing metadata about the game          | Games                   |
| `$BaseInstallDirectory` | `string` | The base game's install directory. Differs from `$InstallDirectory` for addons installed to a sub directory or their own directory; same as `$InstallDirectory` for main games | Games |
| `$BaseGameManifest` | `LANCommander.SDK.GameManifest` | The base game's manifest; same as `$GameManifest` for main games | Games |
| `$DefaultInstallDirectory`  | `string`                                  | The default install directory as specified in the client      | Games                   |
| `$ServerAddress`            | `string`                                  | The source LANCommander server address                        | Games, Redistributables |
| `$Redistributable`          | `LANCommander.SDK.Models.Redistributable` | The redistributable's data object                             | Redistributables        |
## Reporting progress
Install scripts that take a while, such as ones that download extra assets, can show their progress in the launcher's download queue with PowerShell's built-in `Write-Progress` cmdlet. While the script runs, its activity, status and percentage replace the install's progress bar, and `-CurrentOperation` is shown beneath them. Leaving out `-PercentComplete` shows an indeterminate bar.

```powershell
$assets = @('maps.zip', 'textures.zip', 'sounds.zip')

for ($i = 0; $i -lt $assets.Count; $i++) {
    Write-Progress -Activity 'Downloading assets' `
        -Status "$($i + 1) of $($assets.Count)" `
        -PercentComplete (($i + 1) / $assets.Count * 100) `
        -CurrentOperation $assets[$i]

    Invoke-WebRequest -Uri "https://example.com/assets/$($assets[$i])" -OutFile (Join-Path $InstallDirectory $assets[$i])
}

Write-Progress -Activity 'Downloading assets' -Completed
```

When activities are nested with `-ParentId`, the outermost one drives the progress bar, and its most recent child fills in the detail line when the parent has no `-CurrentOperation` of its own. Key change and name change scripts run during an install report progress the same way.

Scripts that run elevated (`# Requires Admin`) report progress the same way, even though the launcher runs them in a separate process.
