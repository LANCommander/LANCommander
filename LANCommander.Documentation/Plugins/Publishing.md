---
sidebar_label: Publishing
sidebar_position: 4
---

# Publishing

Once you've built your plugin, you'll want some way to share it with others. LANCommander installs plugins from NuGet packages, meaning they can be installed either from a `.nupkg` file or from a NuGet registry. This page outlines how to build your plugin package, and which metadata to tag it with so it is discoverable on the NuGet registry. We will also cover how packages can be published via the LANCommander Community plugin repository which aims to reduce the tooling required to get plugins posted to NuGet via trusted publishing.

## The Package
Server administrators are able to install plugins under Settings → Plugins. The final `.nupkg` file can be uploaded from this page, or correctly-tagged packages in the NuGet registry can be found under the **Browse** tab. Launcher plugins can also be installed this way when an administrator wishes to force certain plugins across connected launchers, or the launcher itself may install packages from its settings menu.  A plugin package is an ordinary NuGet package with two conventions:

- Its `lib/net10.0/` folder **is** the drop-in folder. It holds the plugin assembly and every private
  dependency the plugin ships. The host does not install package dependencies, so anything the plugin
  needs beyond the host's own assemblies must be in the package.
- It declares the `LANCommander.Plugin` package type, plus one for each host it runs on:
  `LANCommander.Plugin.Server` and/or `LANCommander.Plugin.Launcher`, matching the `Hosts` in its
  `[LANCommanderPlugin]` attribute. Each host searches its sources for its own type, so a package
  without it can only be installed by entering its exact ID or by uploading it. The names are in
  [`PluginPackageTypes`](/Plugins/API%20Reference#pluginpackagetypes).

Add this to your plugin's project file. It lists the plugin's own assemblies in `PluginAssembly`, which
are the same files that belong in the drop-in folder, and packs them beside the plugin assembly:

```xml
<PropertyGroup>
  <PackageId>MyCompany.MyPlugin</PackageId>
  <Version>1.0.0</Version>

  <!-- LANCommander.Plugin, plus a type per host in [LANCommanderPlugin] -->
  <PackageType>LANCommander.Plugin;LANCommander.Plugin.Server</PackageType>
  <!-- The package carries the plugin's dependencies itself; the host provides the rest -->
  <SuppressDependenciesWhenPacking>true</SuppressDependenciesWhenPacking>
  <NoWarn>$(NoWarn);NU5128</NoWarn>
  <TargetsForTfmSpecificBuildOutput>$(TargetsForTfmSpecificBuildOutput);PackPluginAssemblies</TargetsForTfmSpecificBuildOutput>
</PropertyGroup>

<ItemGroup>
  <!-- The plugin assembly and its private dependencies, by assembly name -->
  <PluginAssembly Include="$(AssemblyName);Humanizer" />
</ItemGroup>

<Target Name="PackPluginAssemblies">
  <ItemGroup>
    <BuildOutputInPackage Include="@(PluginAssembly->'$(OutDir)%(Identity).dll')" Condition="'%(Identity)' != '$(AssemblyName)'" />
  </ItemGroup>
</Target>
```

Then `dotnet pack -c Release` writes the package, and `dotnet nuget push` publishes it to nuget.org or
any other feed.

:::note
Put assemblies directly in `lib/net10.0/`, not in subfolders. Without a `.deps.json` the loader
resolves a plugin's assemblies from the top of its folder only, so assemblies under subfolders such as
`runtimes/` are not found. Other files the plugin reads itself may sit in subfolders. The exception is
translations: satellite assemblies go in a folder per culture (`lib/net10.0/de/`), which `dotnet pack`
does for you. See [Localization](/Plugins/Localization).
:::

### How the Host Loads the Plugin

When a package is installed, the host checks it before accepting it. It needs exactly one assembly with `[LANCommanderPlugin]`, a `Hosts` value that includes the host installing it, and a `MinHostVersion` / `MaxHostVersion` range that covers the running host. A package that fails any of these is rejected with the reason. The plugin is installed into a folder named after that assembly.

Installs, updates and uninstalls all take effect the next time the host restarts. A plugin's lifecycle exists for the entire execution of the host process.

## Package Metadata

LANCommander reads the standard NuGet metadata from your package. Set it in your project file and each MSBuild property becomes the `.nuspec` element as defined below:

| Project property | `.nuspec` element | Where LANCommander shows it |
| --- | --- | --- |
| `PackageId` | `id` | Under the plugin's name in the installed list. Also decides whether the package can be marked **Official** (see [Official plugins](#official-plugins)). |
| `Version` | `version` | The installed version, and the version compared when checking for updates. |
| `Title` | `title` | The package's name when browsing a source, and the heading for the plugin in the release notes shown after an update. Falls back to the ID. |
| `Authors` | `authors` | "by …" beside the name when browsing a source. |
| `Description` | `description` | The line under the name when browsing a source. Falls back to the ID. |
| `PackageIcon` | `icon` | The icon when browsing a source, when the source provides one. nuget.org serves the embedded icon. |
| `PackageProjectUrl` | `projectUrl` | **Project website** in the plugin's row menu. |
| `RepositoryUrl` | `repository` | **Source code** in the plugin's row menu. Shown once if it's the same as the project URL. |
| `PackageReleaseNotes` | `releaseNotes` | The release notes dialog. See [Release notes](#release-notes). |

Links must be absolute `http` or `https` URLs. Anything else is not shown.

```xml
<PropertyGroup>
  <PackageId>MyCompany.MyPlugin</PackageId>
  <Version>1.2.0</Version>
  <Title>My Plugin</Title>
  <Authors>My Company</Authors>
  <Description>What the plugin adds to LANCommander, in one sentence.</Description>
  <PackageIcon>icon.png</PackageIcon>
  <PackageProjectUrl>https://example.com/my-plugin</PackageProjectUrl>
  <RepositoryUrl>https://github.com/mycompany/my-plugin</RepositoryUrl>
</PropertyGroup>

<ItemGroup>
  <None Include="icon.png" Pack="true" PackagePath="\" />
</ItemGroup>
```

## Release notes

When a plugin moves to a new version, LANCommander shows that version's release notes:

- **On the server**, the first administrator to load a page after the restart sees a dialog listing every plugin that was updated. The notes can be opened again at any time from **Release notes** in the plugin's row menu under **Settings → Plugins**.
- **In the launcher**, the same dialog appears when the launcher starts after the update. The notes can be opened again from the plugin's entry on the launcher's **Settings → Plugins** page.

The notes come from the package's `releaseNotes` element, which you set with the `PackageReleaseNotes`
property:

```xml
<PropertyGroup>
  <PackageReleaseNotes>
- Widgets spin faster
- Fixed a crash when the widget list is empty
  </PackageReleaseNotes>
</PropertyGroup>
```

### Keeping release notes in files

Writing notes inside the project file gets awkward. A simpler approach is one Markdown file per version, read when the package is packed. It's the same layout LANCommander uses for its own release notes:

```
MyCompany.MyPlugin/
├── MyCompany.MyPlugin.csproj
└── ReleaseNotes/
    ├── 1.1.0.md
    └── 1.2.0.md
```

```xml
<PropertyGroup>
  <_ReleaseNotesFile>$(MSBuildProjectDirectory)/ReleaseNotes/$(Version).md</_ReleaseNotesFile>
  <PackageReleaseNotes Condition="Exists('$(_ReleaseNotesFile)')">$([System.IO.File]::ReadAllText('$(_ReleaseNotesFile)'))</PackageReleaseNotes>
</PropertyGroup>
```

Because the file is chosen by `$(Version)`, this works with a version passed on the command line (`dotnet pack -p:Version=1.2.0`), as release workflows usually do. If you set `Version` in the project file instead, put this group after it, because MSBuild reads properties in order. A version without a file packs with no release notes. To make a missing file fail the pack instead, add a target:

```xml
<Target Name="RequireReleaseNotes" BeforeTargets="GenerateNuspec" Condition="'$(Configuration)' == 'Release'">
  <Error Condition="!Exists('$(_ReleaseNotesFile)')" Text="No release notes for $(Version): add ReleaseNotes/$(Version).md" />
</Target>
```

:::tip
Avoid passing notes with `-p:PackageReleaseNotes=...`. MSBuild treats `;` and `,` in command-line property values as separators, and line breaks are hard to pass through a shell. Reading a file avoids both problems.
:::

### Writing them

Release notes are Markdown. The server and the launcher render it differently, so stick to basic markdown elements:

- Paragraphs, **bold**, *italic* and `inline code`
- Bulleted and numbered lists
- Headings (`###` and smaller, see below)
- Links
- Code blocks, block quotes and horizontal rules

**Do not** use tables, images or raw HTML. The launcher will not render them.

When the update dialog shows your notes, LANCommander puts them under a `## <Title> <Version>` heading and an "Updated from version X." line, so other plugins updated at the same time each get their own section. Use `###` or smaller for any headings in your notes so they sit under that heading. Don't repeat the plugin's name or version at the top.

```markdown
### Added
- Widgets can now be grouped by color.

### Fixed
- A crash when the widget list is empty.
```

### What to expect

- **Only the newest version's notes are shown.** If someone updates from 1.1 straight to 1.3, the dialog says "Updated from version 1.1." but shows only 1.3's notes. Each package carries its own notes and nothing else. If you want people who skip versions to see everything they missed, write notes that cover earlier versions too, or link to a full changelog.
- **Notes are read once, at install.** LANCommander keeps a copy of them with the installed plugin. Fixing a typo in published notes means publishing a new version.
- **Updates from a package only.** The dialog appears when a plugin that was installed from a package is replaced by another version of it. A first install, or replacing a folder that was copied in by hand, shows no dialog. The notes can still be opened from the plugin's row menu.
- **No notes, no menu item.** A package without release notes is listed in the dialog as "This version has no release notes." The **Release notes** menu item is hidden.

## Versioning and updates

Use [Semantic Versioning](https://semver.org/) for your package version. This is standard for NuGet packages, and LANCommander requires it for proper version comparison / sorting.

Updates for plugins are checked based on the source from which they were installed. When installed from a registry, either nuget.org or custom, newer versions are checked from the origin registry. Manually installed plugins do not automatically check for updates.

Prerelease versions (`1.2.0-beta.1`) are only offered:

- When prereleases are turned on: under **Sources** on the server's Plugins page, or with **Offer prerelease versions of plugins** on the launcher's
- When the installed version is itself a prerelease
- The host is running a prerelease version

When a new LANCommander version changes something your plugin depends on, publish a version with a
narrower `MinHostVersion` / `MaxHostVersion` on `[LANCommanderPlugin]` instead of changing the existing
one. A host outside the range rejects the package and keeps the version it has.

## Distributing

### Server Plugins

Publish to nuget.org or any NuGet v3 feed. Administrators search the sources they've enabled on the
server's **Settings → Plugins → Sources** tab: LANCommander HQ, nuget.org, and any feeds they add. They
can also upload the `.nupkg` directly. Attaching the package to your GitHub release makes uploading
easy for anyone who doesn't use a feed.

### Launcher plugins

A launcher plugin is packaged the same way, declaring `LANCommander.Plugin.Launcher` instead of (or as
well as) `LANCommander.Plugin.Server`. Launchers get it in three ways:

- **From the server.** On the server's **Settings → Plugins → Launcher** tab, administrators upload a
  launcher plugin's `.nupkg` or add one from the server's package sources. The server doesn't install
  it. It checks that the package is a launcher plugin and keeps it unchanged for launchers to download
  from `/api/Launcher/Plugins`. Turning on **Required** makes every launcher install it the next time it
  signs in, and keeps players from uninstalling it.
- **From a NuGet registry.** The launcher's **Settings → Plugins** page lists the registries it searches,
  each with a checkbox to turn it on or off. The server it's connected to is on by default. nuget.org is
  listed but off, and players can add other feeds.
- **From a file**, with **Install from File** on the same page.

The launcher checks a package the way the server does, against its own version and `Hosts`. A required
plugin installed when a player signs in starts working after they restart the launcher.

## Official plugins

The Plugins pages mark some packages **Official**:

- packages from the LANCommander HQ registry, where only LANCommander publishes, and
- packages on nuget.org whose ID starts with `LANCommander.Plugins.` and that are owned by the
  [`LANCommander` organization](https://www.nuget.org/profiles/LANCommander).

The ID prefix alone proves nothing, since anyone can publish under it. Packages from other feeds, or
uploaded by hand, are never marked. Avoid the `LANCommander.Plugins.` prefix for third-party plugins so
yours isn't mistaken for an official one.

## Automating releases

The official plugins ([Steam](https://github.com/LANCommander/LANCommander.Plugins.Steam),
[GOG](https://github.com/LANCommander/LANCommander.Plugins.GOG) and
[Relay](https://github.com/LANCommander/LANCommander.Plugins.Relay)) are good templates:

- **`build/PluginPackage.targets`** packs the plugin as described above. It also reads the package
  types from the built assembly's `[LANCommanderPlugin]` attribute, so they can't drift from `Hosts`,
  and packs a package icon and the repository's README.
- **`.github/workflows/Release.yml`** runs when a `vX.Y.Z` or `vX.Y.Z-suffix` tag is pushed. It builds
  and tests with the version from the tag, packs, publishes to nuget.org through Trusted Publishing (so
  no API key is stored), and attaches the package to the tag's GitHub release.

To add release notes to that setup, use the [file per version](#keeping-release-notes-in-files)
approach. The workflow already passes `-p:Version=` from the tag, so it picks up `ReleaseNotes/X.Y.Z.md`
without other changes.

## Checklist

Before you push a release:

- [ ] `Version` is bumped and follows SemVer. Use a prerelease suffix for betas.
- [ ] The package types match `Hosts` in `[LANCommanderPlugin]`.
- [ ] Every private dependency is listed in `PluginAssembly` and sits directly in `lib/net10.0/`.
- [ ] `MinHostVersion` / `MaxHostVersion` cover the LANCommander versions you tested against.
- [ ] `Title`, `Description`, `Authors`, the icon and the URLs are set.
- [ ] Release notes for this version exist, use `###` or smaller headings, and avoid tables, images and
      HTML.
- [ ] You're publishing to the same source as the previous version.
