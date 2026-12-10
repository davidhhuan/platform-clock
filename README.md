# 平台时钟

平台时钟是一款 Windows 11 桌面时钟，以 `HH:mm:ss.fff` 格式显示北京时间（UTC+8）。

## 下载与使用

从 [v1.0.7 Release](https://github.com/davidhhuan/platform-clock/releases/tag/v1.0.7) 下载并运行附件「平台时钟-1.0.7.exe」。GitHub 下载文件名为 `PlatformClock-1.0.7.exe`。

- 支持系统时间、淘宝、拼多多、茅台官网和京东。程序会记住所选时间源，支持手动校准和每两分钟自动校准。
- 置顶悬浮窗支持拖动和缩放。主窗口最小化后，悬浮窗继续走时，退出程序时一并关闭。
- 淘宝提供毫秒级时间戳，校准精度受网络延迟影响。拼多多、茅台官网和京东使用秒级 HTTP `Date` 响应头。

## 编译

在仓库根目录打开 PowerShell，使用 Windows 自带的 .NET Framework 4.x C# 编译器。

```powershell
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
New-Item -ItemType Directory -Force dist | Out-Null
& $csc /codepage:65001 /target:winexe /optimize+ /win32icon:PlatformClock.ico /r:System.Net.Http.dll /r:System.Web.Extensions.dll '/out:dist\平台时钟-1.0.7.exe' PlatformClock.cs
```

检查四个网络时间源。结果包括北京时间、请求往返延迟和估算误差。

```powershell
Start-Process -FilePath '.\dist\平台时钟-1.0.7.exe' -ArgumentList '--probe', 'dist\probe.txt' -Wait
Get-Content -Encoding UTF8 '.\dist\probe.txt'
```

## 许可证

[MIT](LICENSE)
