; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
LCL0001 | Localization | Warning | Resource file couldn't be read
LCL0002 | Localization | Error | Resource key isn't a valid name
LCL0003 | Localization | Error | Resource key is also a group of keys
LCL0004 | Localization | Error | Resource key repeats its group's name
LCL0005 | Localization | Error | Unknown resource key in XAML
