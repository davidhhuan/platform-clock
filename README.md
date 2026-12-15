# 平台时钟

平台时钟是一款 Windows 11 桌面时钟，以 `HH:mm:ss.fff` 格式显示北京时间（UTC+8）。

## 下载与使用

**[直接下载 平台时钟-1.1.1.exe](https://raw.githubusercontent.com/davidhhuan/platform-clock/599905758265725d271f4d76ac881ad271458828/%E5%B9%B3%E5%8F%B0%E6%97%B6%E9%92%9F-1.1.1.exe)**

[查看 v1.1.1 发布说明与附件](https://github.com/davidhhuan/platform-clock/releases/tag/v1.1.1)

- 支持系统时间、淘宝、拼多多、茅台官网和京东。程序会记住所选时间源，支持手动校准和每两分钟自动校准。
- 置顶悬浮窗支持拖动和缩放，重新打开时会恢复位置和尺寸。主窗口最小化后，悬浮窗继续走时，并在活动期间同时显示剩余时间。
- 淘宝提供毫秒级时间戳，校准精度受网络延迟影响。拼多多、茅台官网和京东使用秒级 HTTP `Date` 响应头。

## 活动倒计时

选择时间源，输入活动的北京时间日期与时刻，选择提前提醒时间，再点「开始倒计时」。默认提前 30 秒，也可选择 10 秒、1 分钟或关闭提前提醒。程序运行时会在到点弹出置顶提示并播放系统提示音，即使主窗口已最小化。提示显示 10 秒，也可手动关闭。到点提示会替换尚未关闭的提前提示，并重新计时 10 秒。若活动在午夜后，请把日期设为次日。编辑后点「重新开始」会应用新的活动设置。

时间偏移默认关闭。选择「提前」或「延迟」后填入非负整数毫秒。界面显示调整后的完整北京时间日期和毫秒。倒计时、提醒、窗口提前激活及到点动作均以这个时间为准。

日期可选「当天」或「指定日期」。当天以所选时间源的北京时间为准，开始后锁定日期。时、分、秒可分别用下拉框或键盘选择。点击「保存配置」时才保存一份活动配置，重启后恢复上次保存的输入。点击「开始倒计时」使用当前输入。指定窗口仅保存进程名和窗口标题，两者能唯一匹配时才恢复选中。

网络时间源须先成功校准。短暂失败时，样本未满 5 分钟可继续使用，并显示「旧校准」。样本满 5 分钟或系统从睡眠恢复时，活动会等待校准并暂停提醒，主时钟用带「本机」标识的系统时间继续走时。恢复校准时，若已过目标且在 60 秒内，会补发一次到点提醒。超过 60 秒则显示「已错过」。

活动运行期间，切换时间源或退出程序都会要求确认。每次运行可设置一个活动，退出后活动清除。

活动期间，悬浮窗上方显示毫秒级北京时间，下方显示剩余时间。旧校准或暂停状态另起一行。活动结束或取消时恢复单行时钟和原窗口尺寸。到点或错过的结果保留在主窗口。

### Bark 提前通知

在「提前提醒」下输入完整 HTTPS 推送链接，例如 `https://api.day.app/<key>` 或自建服务的 `https://example.com/bark/<key>`。输入框直接显示完整链接，保存配置时用当前 Windows 用户的 DPAPI 加密保存。有效链接会在提前提醒时向对应的 `/push` 发送一次 JSON 请求，可与任意到点动作组合。留空、关闭提前提醒或错过提前提醒时不会发送。 [Bark 官方教程](https://github.com/Finb/Bark/blob/master/docs/tutorial.md)

`api.day.app` 的链接可带通知标题、正文和查询参数。平台时钟从第一段提取设备 Key，并使用自己生成的通知内容及默认参数。自建服务请填写「服务路径 / 设备 Key」形式。点击输入框旁的「试发」会用当前链接发送一条测试通知，界面会显示 API 结果，无需启动或保存倒计时。

### 到点动作

- **桌面提醒**是默认设置。
- **运行本机程序**需要选择一个 `.exe` 并可填写启动参数。成功启动或失败的结果显示在主窗口底部。
- **发送按键**可输入单键 `F7` 或组合键 `Ctrl+Shift+F7`，也可点「试发一次」测试。默认保留当前前台窗口，已注册的全局快捷键可按其本身的规则响应。
- 勾选「激活指定窗口」后，选择目标窗口和提前量（默认 1 秒）。到点时若目标失去焦点，程序会尝试切回并确认目标窗口处于前台。窗口已关闭或无法确认焦点时会跳过。主窗口会报告是否发送按键，目标程序的响应取决于它对该快捷键的处理。
- **点击屏幕**使用物理像素坐标，可手填有符号的 X、Y 或用「取点」读取光标位置。Enter 确认，Esc 取消，取点时不会点击。到点时检查坐标是否位于任一有效屏幕，在目标处单击一次鼠标左键，光标留在该处。主窗口报告点击或跳过原因。

每个活动的到点动作最多执行一次。校准恢复时若已到活动时间，仍按补提醒规则处理，主窗口会报告已跳过动作。

## 编译

在仓库根目录打开 PowerShell，使用 Windows 自带的 .NET Framework 4.x C# 编译器。

```powershell
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
New-Item -ItemType Directory -Force dist | Out-Null
& $csc /codepage:65001 /target:winexe /optimize+ /win32icon:PlatformClock.ico /r:System.Net.Http.dll /r:System.Web.Extensions.dll /r:System.Security.dll '/out:dist\平台时钟-1.1.2.exe' PlatformClock.cs
```

检查四个网络时间源。结果包括北京时间、请求往返延迟和估算误差。

```powershell
New-Item -ItemType Directory -Force 'dist/tmp' | Out-Null
Start-Process -FilePath '.\dist\平台时钟-1.1.2.exe' -ArgumentList '--probe', 'dist\tmp\probe.txt' -Wait
Get-Content -Encoding UTF8 '.\dist\tmp\probe.txt'
```

## 测试

在 Windows 桌面会话中运行固定时间和窗口测试。测试会打开临时窗口，使用模拟的网络校准结果及临时注册表项。按键测试仅在成功注册独立监听器后发送 `Ctrl+Shift+F24`。

```powershell
New-Item -ItemType Directory -Force 'dist/tmp' | Out-Null
& $csc /codepage:65001 /target:exe /main:PlatformClockTests /r:System.Net.Http.dll /r:System.Web.Extensions.dll /r:System.Security.dll /out:dist\tmp\PlatformClockTests.exe PlatformClock.cs tests\PlatformClockTests.cs
.\dist\tmp\PlatformClockTests.exe
```

## 许可证

[MIT](LICENSE)
