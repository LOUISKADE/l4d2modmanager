# Third-Party Notices & Attributions

## Unofficial Tool & Trademark Disclaimer

**L4D2 安全屋 MOD 管理器 (L4D2ModManager)** is an independent, open-source community utility. It is **not affiliated with, endorsed by, sponsored by, or officially connected with Valve Corporation**.

*Left 4 Dead*, *Left 4 Dead 2*, *Steam*, and *Steam Workshop* are trademarks and/or registered trademarks of Valve Corporation in the U.S. and/or other countries.

---

## Proprietary Runtime Notice (`steam_api64.dll`)

- **Component**: `steam_api64.dll` (Steamworks SDK Native Runtime)
- **Copyright**: Valve Corporation
- **License**: Proprietary — Valve Steamworks SDK License Agreement
- **Distribution Status**: **Excluded from this open-source repository.** Source builds compile and pass all automated tests without `steam_api64.dll`. Developers wishing to enable optional Steam Workshop cloud unsubscribe functionality in local builds may place a legitimate `steam_api64.dll` obtained from the official Valve Steamworks SDK (or their own Steam installation) at `src/L4D2Mods.Desktop/Native/win-x64/steam_api64.dll`.

---

## Open-Source Libraries & Build Tooling

This project uses the following third-party open-source packages and build tools:

| Component | Version | License | Source / Maintainer |
| --- | --- | --- | --- |
| **ValvePak** | 7.2.0.221 | MIT License | SteamDatabase (`SteamDatabase/ValvePak`) |
| **ValveKeyValue** | 0.80.0.542 | MIT License | SteamDatabase (`SteamDatabase/ValveKeyValue`) |
| **CommunityToolkit.Mvvm** | 8.4.2 | MIT License | .NET Foundation (`CommunityToolkit/dotnet`) |
| **Microsoft.Data.Sqlite** | 10.0.15 | MIT License | Microsoft / .NET Foundation (`dotnet/efcore`) |
| **Steamworks.NET** | 2024.8.0 | MIT License | Riley Labrecque (`rlabrecque/Steamworks.NET`) |
| **Microsoft.NET.Test.Sdk** | 18.12.0 | MIT License | Microsoft (`microsoft/vstest`) |
| **xUnit.v3** | 4.0.3 | Apache-2.0 License | .NET Foundation (`xunit/xunit`) |
| **xunit.runner.visualstudio** | 4.0.3 | Apache-2.0 License | .NET Foundation (`xunit/xunit`) |
| **Inno Setup 6** *(installer packaging tool)* | 6.x | Inno Setup License | Jordan Russell (`jrsoftware/issrc`) |

All MIT and Apache-2.0 licensed dependencies remain the property of their respective copyright holders. Refer to each project's repository or NuGet package metadata for full license texts.
