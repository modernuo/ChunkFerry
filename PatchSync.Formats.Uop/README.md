# PatchSync.Formats.Uop

PatchSync format plugin (`uop-v1`) for Ultima Online .uop (MYP) containers: each entry's stored data is one delta unit. Also provides the `vanilla-uo` managed-set preset.

## Install

```
dotnet add package PatchSync.Formats.Uop
```

## Usage

Add the plugin to the SDK `FormatRegistry` so releases that contain .uop files patch entry by entry:

```csharp
using PatchSync.Formats.Uop;
using PatchSync.SDK.Formats;
var formats = FormatRegistry.Empty.Add(new UopFormat());
```

See the [PatchSync documentation](https://github.com/modernuo/PatchSync/tree/main/docs) for the release layout, CLI and hosting guides.
