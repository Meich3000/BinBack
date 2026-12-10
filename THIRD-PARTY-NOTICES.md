# Third-party notices / Drittanbieter-Hinweise

BinBack — Copyright (C) 2026 Meich3000 — is licensed under the GNU General Public License v3.0 ([LICENSE](LICENSE)).

The published `BinBack.exe` (self-contained single file) includes the following third-party components. All of
them are licensed under the MIT License, which is compatible with the GPL-3.0. Their copyright notices and license
texts follow; complete notice files of the components are in [licenses/](licenses/). The same texts are shown in the
app under Settings → About → License texts.

| Component | Version | License | Copyright | Source |
|---|---|---|---|---|
| .NET Runtime (Microsoft.NETCore.App) | 10.0.5 | MIT | .NET Foundation and Contributors | https://github.com/dotnet/runtime |
| Windows Desktop Runtime (WPF, Microsoft.WindowsDesktop.App) | 10.0.5 | MIT | .NET Foundation and Contributors | https://github.com/dotnet/wpf |
| WPF-UI, WPF-UI.Abstractions | 4.3.0 | MIT | Leszek Pomianowski and WPF UI Contributors | https://github.com/lepoco/wpfui |
| CommunityToolkit.Mvvm | 8.4.2 | MIT | .NET Foundation and Contributors | https://github.com/CommunityToolkit/dotnet |
| Microsoft.Extensions.DependencyInjection (+ .Abstractions) | 10.0.1 | MIT | Microsoft Corporation | https://github.com/dotnet/runtime |
| System.Management | 10.0.16 | MIT | Microsoft Corporation | https://github.com/dotnet/runtime |
| System.IO.Abstractions, TestableIO.System.IO.Abstractions(.Wrappers) | 23.1.1 | MIT | Tatham Oddie and friends | https://github.com/TestableIO/System.IO.Abstractions |
| Testably.Abstractions.FileSystem.Interface | 11.1.0 | MIT | Testably | https://github.com/Testably/Testably.Abstractions |
| TaskScheduler (Microsoft.Win32.TaskScheduler) | 2.12.2 | MIT | David Hall | https://github.com/dahall/taskscheduler |

Components included in WPF-UI (VirtualizingWrapPanel, Fluent UI System Icons, parts of dotnet/wpf and
microsoft-ui-xaml) are listed in [licenses/WPF-UI-ThirdPartyNotices.txt](licenses/WPF-UI-ThirdPartyNotices.txt).
WPF-UI embeds the Fluent System Icons fonts (MIT). The "Segoe Fluent Icons" font mentioned there is not distributed
with BinBack; it is only referenced by name and comes from Windows.

Notices of the .NET runtime: [licenses/dotnet-runtime-THIRD-PARTY-NOTICES.txt](licenses/dotnet-runtime-THIRD-PARTY-NOTICES.txt),
[licenses/System.Management-THIRD-PARTY-NOTICES.txt](licenses/System.Management-THIRD-PARTY-NOTICES.txt); of the
MVVM Toolkit: [licenses/CommunityToolkit-ThirdPartyNotices.txt](licenses/CommunityToolkit-ThirdPartyNotices.txt).

Test-only packages (xUnit, coverlet, Microsoft.NET.Test.Sdk, TestableIO TestingHelpers) are not part of the published
program.

## MIT License

The following text applies to each component in the table above, with the copyright line given there.

```
MIT License

Copyright (c) <see table above>

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Trademarks / Marken

Windows is a trademark of the Microsoft group of companies. BinBack is an independent project and is not
affiliated with, endorsed or sponsored by Microsoft.
