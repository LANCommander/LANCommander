---
sidebar_label: Localization
sidebar_position: 4
---

# Localizing a Plugin

A localization provider is built in an accessible for plugins to use. This ensures that plugins can be localized for other languages and cultures. Both the server and launcher provide access to [`IStringLocalizer<T>`](https://learn.microsoft.com/dotnet/api/microsoft.extensions.localization.istringlocalizer-1). The keys and values for strings are defined in `.resx` files.

The `.resx` file used to resolve localized strings is determined from launcher settings or the user's culture in the server UI. A string with no translation for the selected language falls back and tries the language's parent (i.e. first `pt-BR` is tried, then `pt`) with a final fallback to English in the base `Strings.resx`.

## Add the strings

Put the English in `Resources/Strings.resx`, with a file for each language beside it:

```text
MyPlugin/
  Resources/
    Strings.resx        English, and the list of every key
    Strings.de.resx     German
    Strings.ja.resx     Japanese
  MyPlugin.csproj
```

Then list the English file in the project:

```xml
<ItemGroup>
  <AdditionalFiles Include="Resources\Strings.resx" />
</ItemGroup>
```

The LANCommander SDK package includes a source generator that parses the `Strings.resx` file and creates a class with a constant for every key. These constants are to be used in place of hardcoded "magic" strings when resolving localization keys.

The generated class is `MyPlugin.Resources.Strings`. This class can be extended by declaring a partial class of the same name:

```csharp
namespace MyPlugin.Resources;

internal sealed partial class Strings;
```

### Name the keys

Group keys with dots, from the area of the plugin down to the thing on screen and the part of it the
string is:

```text
Settings.Title
Sync.Status.Synced
Sync.Server.Address.Label
Sync.Server.Address.Placeholder
```

The build fails on a key that can't become a constant:

| Rule | Problem | Example |
|------|---------|---------|
| LCL0002 | A part isn't a C# name: letters, digits and underscores, not starting with a digit | `Sync.2Way`, `Sync..Title` |
| LCL0003 | A key is a string and also the start of other keys | `Sync.Server` beside `Sync.Server.Address.Label`. Rename it `Sync.Server.Label` |
| LCL0004 | A part has the same name as the part before it, or a first part is named `Strings` | `Sync.Sync.Title` |

Indexed placeholders are available, so multiple parameters can be fed into a string with the format `{0}`. Use a `<comment>` to say what each placeholder holds.

```xml
<data name="Sync.Status.Synced" xml:space="preserve">
  <value>{0} notes synced from {1}</value>
  <comment>{0}: number of notes, {1}: the server's name</comment>
</data>
```

## Look strings up

Inject `IStringLocalizer<Strings>` into anything the host creates from your service registrations:

```csharp
using Microsoft.Extensions.Localization;
using MyPlugin.Resources;

public sealed class MySettingsExtension(IStringLocalizer<Strings> localizer) : ISettingsPageExtension
{
    public string Title => localizer.GetString(Strings.Settings.Title);

    public Control BuildContent() => new TextBlock
    {
        Text = localizer.GetString(Strings.Sync.Status.Synced, count, serverName),
    };
}
```

It's recommended to look up string using the `GetString` extension methods from `Microsoft.Extensions.Localization` rather than using the indexer. The `IStringLocalizer` interface comes with the LANCommander SDK. Plugins don't need to reference a localization package of their own.

### In server pages

Razor components in a server plugin inject it the same way:

```razor
@using Microsoft.Extensions.Localization
@using MyPlugin.Resources
@inject IStringLocalizer<Strings> L

<h2>@L.GetString(Strings.Settings.Title)</h2>
```

## Package the translations

The build compiles each `Strings.<culture>.resx` into a satellite assembly in a folder named after the
culture, for example `de/MyPlugin.resources.dll`. `dotnet pack` puts these under
`lib/net10.0/<culture>/`, and installing the package keeps those folders. If you deploy by hand, copy
the culture folders into the plugin's folder along with its assemblies:

```text
Plugins/
  MyPlugin/
    MyPlugin.dll
    de/
      MyPlugin.resources.dll
    ja/
      MyPlugin.resources.dll
```

:::note
The `PackPluginAssemblies` target in [Getting Started](/Plugins/Getting%20Started#6-package-a-server-plugin)
packs your private dependencies' assemblies, but not their satellites. That only matters if a dependency
shows its own text to users. In that case, add its culture folders to `BuildOutputInPackage` too, with
the culture as the `TargetPath` folder.
:::

## Which languages

The launcher offers English, German, Spanish, French, Italian, Brazilian Portuguese, Dutch, Japanese,
Simplified Chinese, Korean and Ukrainian. Name your files after the neutral culture so every regional
variant finds them: `Strings.pt.resx` serves `pt-BR`, and `Strings.zh.resx` serves Chinese.
