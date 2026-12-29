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

## Native launcher build tooling

SafehouseLauncher.exe is built with Zig 0.14.1 targeting x86_64-windows-gnu. The compiler is not distributed in application packages. The following notices accompany the native build.

### Zig 0.14.1 (ziglang.org)

~~~text
The MIT License (Expat)

Copyright (c) Zig contributors

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in
all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN
THE SOFTWARE.
~~~

### mingw-w64 runtime (as supplied with Zig)

~~~text
With exception of certain parts that are prominently marked as being
in the Public Domain, BSD, or LGPL this Software is provided under the
Zope Public License (ZPL) Version 2.1.

Copyright (c) 2009 - 2013 by the mingw-w64 project

See the AUTHORS file for the list of contributors to the mingw-w64 project.

This license has been certified as open source. It has also been designated
as GPL compatible by the Free Software Foundation (FSF).

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

   1. Redistributions in source code must retain the accompanying copyright
      notice, this list of conditions, and the following disclaimer.
   2. Redistributions in binary form must reproduce the accompanying
      copyright notice, this list of conditions, and the following disclaimer
      in the documentation and/or other materials provided with the
      distribution.
   3. Names of the copyright holders must not be used to endorse or promote
      products derived from this software without prior written permission
      from the copyright holders.
   4. The right to distribute this software or to use it for any purpose does
      not give you the right to use Servicemarks (sm) or Trademarks (tm) of
      the copyright holders.  Use of them is covered by separate agreement
      with the copyright holders.
   5. If any files are modified, you must cause the modified files to carry
      prominent notices stating that you changed the files and the date of
      any change.

Disclaimer

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS ``AS IS'' AND ANY EXPRESSED
OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED WARRANTIES
OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE DISCLAIMED. IN NO
EVENT SHALL THE COPYRIGHT HOLDERS BE LIABLE FOR ANY DIRECT, INDIRECT,
INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT
LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES; LOSS OF USE, DATA,
OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY THEORY OF
LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT (INCLUDING
NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS SOFTWARE,
EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
~~~
