# 平台时钟

平台时钟是一款 Windows 11 桌面时钟，以 `HH:mm:ss.fff` 格式显示北京时间（UTC+8）。

## 下载与使用

已发布版本可在 [GitHub Releases](https://github.com/davidhhuan/platform-clock/releases) 下载。当前源码可按下文编译为 `平台时钟-1.1.0.exe`。

- 支持系统时间、淘宝、拼多多、茅台官网和京东。程序会记住所选时间源，支持手动校准和每两分钟自动校准。
- 置顶悬浮窗支持拖动和缩放，重新打开时会恢复位置和尺寸。主窗口最小化后，悬浮窗继续显示时钟或倒计时。
- 淘宝提供毫秒级时间戳，校准精度受网络延迟影响。拼多多、茅台官网和京东使用秒级 HTTP `Date` 响应头。

## 活动倒计时（1.1.0）

选择时间源，输入活动的北京时间日期与时刻，选择提前提醒时间，再点「开始倒计时」。默认提前 30 秒，也可选择 10 秒、1 分钟或关闭提前提醒。程序运行时会在到点弹出置顶提示并播放系统提示音，即使主窗口已最小化。若活动在午夜后，请把日期设为次日。编辑时间后点「重新开始」会替换当前活动。

网络时间源须先成功校准。短暂失败时，样本未满 5 分钟可继续使用，并显示「旧校准」。样本满 5 分钟或系统从睡眠恢复时，活动会等待校准并暂停提醒，主时钟用带「本机」标识的系统时间继续走时。恢复校准时，若已过目标且在 60 秒内，会补发一次到点提醒。超过 60 秒则显示「已错过」。

活动运行期间，切换时间源或退出程序都会要求确认。每次运行可设置一个活动，退出后活动清除。

悬浮窗在倒计时期间提示旧校准或暂停状态，活动结束后恢复显示北京时间。活动结果保留在主窗口。

## 编译

在仓库根目录打开 PowerShell，使用 Windows 自带的 .NET Framework 4.x C# 编译器。

```powershell
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
New-Item -ItemType Directory -Force dist | Out-Null
& $csc /codepage:65001 /target:winexe /optimize+ /win32icon:PlatformClock.ico /r:System.Net.Http.dll /r:System.Web.Extensions.dll '/out:dist\平台时钟-1.1.0.exe' PlatformClock.cs
```

检查四个网络时间源。结果包括北京时间、请求往返延迟和估算误差。

```powershell
Start-Process -FilePath '.\dist\平台时钟-1.1.0.exe' -ArgumentList '--probe', 'dist\probe.txt' -Wait
Get-Content -Encoding UTF8 '.\dist\probe.txt'
```

## 测试

在 Windows 桌面会话中运行固定时间和窗口测试。测试会打开临时窗口，使用模拟的网络校准结果及临时注册表项。

```powershell
& $csc /codepage:65001 /target:exe /main:PlatformClockTests /r:System.Net.Http.dll /r:System.Web.Extensions.dll /out:dist\PlatformClockTests.exe PlatformClock.cs tests\PlatformClockTests.cs
.\dist\PlatformClockTests.exe
```

## 许可证

[MIT](LICENSE)
