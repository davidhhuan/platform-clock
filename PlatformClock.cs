using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Media;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;
using System.Collections.Generic;

[assembly: AssemblyVersion("1.1.6.0")]
[assembly: AssemblyFileVersion("1.1.6.0")]

static class Bark
{
    internal const string DefaultUrl = "https://api.day.app/";
    internal static readonly Uri OfficialEndpoint = new Uri(DefaultUrl + "push");

    internal static bool IsDeviceId(string value)
    {
        return value.Length > 0 && value.All(c => char.IsLetterOrDigit(c) && c <= 127 || c == '-' || c == '_');
    }
    // Standalone builds using the inbox .NET Framework compiler can default to TLS 1.0.
    static readonly HttpClient Client = new HttpClient(new HttpClientHandler {
        AllowAutoRedirect = false, UseCookies = false, SslProtocols = System.Security.Authentication.SslProtocols.Tls12
    }) {
        Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 65536
    };

    internal static bool TryParse(string url, out Uri endpoint, out string key)
    {
        endpoint = null;
        key = null;
        Uri uri;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.Host.Length == 0 || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0) return false;
        string path = uri.AbsolutePath.TrimEnd('/');
        string prefix;
        string keySegment;
        if (string.Equals(uri.IdnHost, "api.day.app", StringComparison.OrdinalIgnoreCase))
        {
            if (path.Length == 0) return false;
            var segments = path.Substring(1).Split('/');
            if (segments.Length > 4 || segments.Any(segment => segment.Length == 0)) return false;
            prefix = "";
            keySegment = segments[0];
        }
        else
        {
            int slash = path.LastIndexOf('/');
            if (slash < 0 || uri.Query.Length != 0) return false;
            prefix = path.Substring(0, slash);
            keySegment = path.Substring(slash + 1);
        }
        key = Uri.UnescapeDataString(keySegment);
        if (key.Length == 0 || key == "push" || key.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c == '/' || c == '\\')) return false;
        endpoint = new Uri(uri.GetLeftPart(UriPartial.Authority) + prefix + "/push");
        return true;
    }

    internal static Task<string> Send(Uri endpoint, string key, DateTimeOffset? target)
    {
        return Send(Client, endpoint, key, target);
    }

    internal static async Task<string> Send(HttpClient client, Uri endpoint, string key, DateTimeOffset? target)
    {
        try
        {
            var json = new JavaScriptSerializer().Serialize(new {
                device_key = key, title = target.HasValue ? "平台时钟 · 活动即将开始" : "平台时钟 · Bark 试发",
                body = target.HasValue ? "预计到点（北京时间）" + target.Value.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)
                    : "这是一条来自平台时钟的测试通知。"
            });
            using (var content = new StringContent(json, Encoding.UTF8, "application/json"))
            using (var response = await client.PostAsync(endpoint, content).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode) return "Bark 通知失败：HTTP " + (int)response.StatusCode + "。";
                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                var result = new JavaScriptSerializer().DeserializeObject(body) as Dictionary<string, object>;
                object code;
                if (result != null && result.TryGetValue("code", out code) && code is int && (int)code == 200)
                    return "Bark API 已接受推送请求。";
                return "Bark 通知失败：服务器未确认接受。";
            }
        }
        catch (HttpRequestException) { return "Bark 通知失败：无法连接服务器。"; }
        catch (OperationCanceledException) { return "Bark 通知失败：请求超时或取消。"; }
        catch (ArgumentException) { return "Bark 通知失败：服务器响应格式无效。"; }
        catch (InvalidOperationException) { return "Bark 通知失败：服务器响应格式无效。"; }
    }
}

sealed class Countdown
{
    internal static readonly TimeSpan BeijingOffset = TimeSpan.FromHours(8);
    internal enum Result { None, Early, Due, RecoveredDue }
    internal enum Phase { Running, Waiting, Due, Missed }

    internal readonly int Source;
    internal readonly DateTimeOffset Target;
    readonly DateTimeOffset earlyAt;
    bool earlyHandled;
    internal Phase State { get; private set; }
    internal bool Pending { get { return State == Phase.Running || State == Phase.Waiting; } }

    internal static DateTimeOffset BeijingTarget(DateTime date, TimeSpan time)
    {
        return new DateTimeOffset(DateTime.SpecifyKind(date.Date.Add(time), DateTimeKind.Unspecified), BeijingOffset);
    }

    internal enum OffsetMode { None, Earlier, Later }

    internal static bool TryOffset(DateTimeOffset original, OffsetMode mode, string milliseconds, out DateTimeOffset target, out string error)
    {
        target = original;
        error = null;
        if (mode == OffsetMode.None) return true;
        long amount;
        if (!long.TryParse(milliseconds.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out amount))
        {
            error = "时间偏移必须是有效的非负整数毫秒。";
            return false;
        }
        try
        {
            long ticks = checked(amount * TimeSpan.TicksPerMillisecond);
            target = original.AddTicks(mode == OffsetMode.Earlier ? -ticks : ticks);
            return true;
        }
        catch (OverflowException) { error = "时间偏移超出可用日期范围。"; }
        catch (ArgumentOutOfRangeException) { error = "时间偏移超出可用日期范围。"; }
        return false;
    }

    internal Countdown(int source, DateTimeOffset target, int earlySeconds, DateTimeOffset now)
    {
        if (target <= now) throw new ArgumentOutOfRangeException("target");
        Source = source;
        Target = target;
        earlyAt = target.UtcDateTime.Ticks < earlySeconds * TimeSpan.TicksPerSecond
            ? DateTimeOffset.MinValue : target.UtcDateTime.AddSeconds(-earlySeconds);
        earlyHandled = earlySeconds == 0 || now >= earlyAt;
    }

    internal Result Update(DateTimeOffset? now)
    {
        if (!Pending) return Result.None;
        if (!now.HasValue)
        {
            State = Phase.Waiting;
            return Result.None;
        }
        bool recovered = State == Phase.Waiting;
        if (now.Value >= Target)
        {
            if (recovered && now.Value - Target > TimeSpan.FromSeconds(60))
            {
                State = Phase.Missed;
                return Result.None;
            }
            State = Phase.Due;
            return recovered ? Result.RecoveredDue : Result.Due;
        }
        State = Phase.Running;
        if (earlyHandled || now.Value < earlyAt) return Result.None;
        earlyHandled = true;
        return Result.Early;
    }

    internal string Display(DateTimeOffset? now)
    {
        if (State == Phase.Due) return "已到点";
        if (State == Phase.Missed) return "已错过";
        if (!now.HasValue) return "--:--:--";
        var remaining = TimeSpan.FromSeconds(Math.Ceiling((Target - now.Value).TotalSeconds));
        string time = remaining.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
        return remaining.Days == 0 ? time : string.Format("{0} 天 {1}", remaining.Days, time);
    }
}

sealed class ArrivalAction
{
    internal enum Mode { Reminder, Program, Keys, Click }

    internal readonly Mode Kind;
    internal string Path, Arguments;
    internal DesktopKeys.Shortcut Shortcut;
    internal DesktopKeys.TargetWindow Window;
    internal int LeadSeconds;
    internal Point ClickPoint;
    bool prepared, finished;
    long firstActivation;

    internal ArrivalAction(Mode mode) { Kind = mode; }

    internal Task<string> Advance(Countdown activity, DateTimeOffset? now, Countdown.Result result, Func<bool> stillCurrent)
    {
        if (finished || Kind == Mode.Reminder) return null;
        if (result == Countdown.Result.RecoveredDue || activity.State == Countdown.Phase.Missed)
        {
            finished = true;
            return Task.FromResult("已跳过动作：恢复校准时已到活动时间。");
        }
        if (result == Countdown.Result.Due)
        {
            finished = true;
            return Execute(stillCurrent);
        }
        if (!prepared && Window != null && activity.Pending && now.HasValue && now.Value < activity.Target &&
            activity.Target - now.Value <= TimeSpan.FromSeconds(LeadSeconds))
        {
            long timestamp = Stopwatch.GetTimestamp();
            if (firstActivation == 0 || timestamp - firstActivation >= Stopwatch.Frequency / 10)
            {
                prepared = Window.TryActivate() || firstActivation != 0;
                firstActivation = timestamp;
            }
        }
        return null;
    }

    internal async Task<string> Execute(Func<bool> stillCurrent)
    {
        if (Kind == Mode.Click) return DesktopKeys.Click(ClickPoint);
        if (Kind == Mode.Keys)
        {
            if (Window != null && !Window.TryActivate())
            {
                // Activation messages can reach the target after SetForegroundWindow returns.
                var wait = Stopwatch.StartNew();
                while (stillCurrent() && Window.IsOpen && !Window.IsForeground && wait.ElapsedMilliseconds < 180)
                    await Task.Delay(20);
                if (!Window.IsForeground)
                    return Window.IsOpen ? "已跳过按键：无法确认目标窗口处于前台。" : "已跳过按键：目标窗口已关闭。";
            }
            if (!stillCurrent()) return null;
            return DesktopKeys.Send(Shortcut, Window);
        }
        try
        {
            using (var process = Process.Start(new ProcessStartInfo(Path, Arguments) {
                UseShellExecute = false, WorkingDirectory = System.IO.Path.GetDirectoryName(Path)
            }))
                return process != null ? "已启动程序：" + System.IO.Path.GetFileName(Path) : "程序启动失败。";
        }
        catch (Win32Exception ex) { return "程序启动失败：" + ex.Message; }
        catch (InvalidOperationException ex) { return "程序启动失败：" + ex.Message; }
    }
}

static class DesktopKeys
{
    internal sealed class Shortcut
    {
        internal readonly Keys[] Sequence;
        internal readonly string Text;

        internal Shortcut(Keys[] sequence, string text) { Sequence = sequence; Text = text; }
    }

    internal sealed class TargetWindow
    {
        internal readonly IntPtr Handle;
        internal readonly uint ProcessId;
        readonly string title;

        internal TargetWindow(IntPtr handle, uint processId, string title)
        {
            Handle = handle;
            ProcessId = processId;
            this.title = title;
        }

        internal bool IsOpen
        {
            get
            {
                uint id;
                return GetWindowThreadProcessId(Handle, out id) != 0 && id == ProcessId;
            }
        }

        internal bool IsForeground { get { return IsOpen && GetForegroundWindow() == Handle; } }

        internal bool TryActivate()
        {
            if (!IsOpen || !IsWindowVisible(Handle)) return false;
            if (GetForegroundWindow() == Handle) return true;
            if (IsIconic(Handle)) ShowWindowAsync(Handle, 9); // SW_RESTORE
            SetForegroundWindow(Handle);
            return IsForeground;
        }

        public override string ToString() { return title; }

        internal string ProcessName()
        {
            try { using (var process = Process.GetProcessById((int)ProcessId)) return process.ProcessName; }
            catch (ArgumentException) { return ""; }
            catch (InvalidOperationException) { return ""; }
            catch (Win32Exception) { return ""; }
        }
    }

    static readonly Dictionary<string, Keys> Modifiers = new Dictionary<string, Keys>(StringComparer.OrdinalIgnoreCase) {
        { "Ctrl", Keys.LControlKey }, { "Shift", Keys.LShiftKey }, { "Alt", Keys.LMenu }, { "Win", Keys.LWin }
    };

    internal static Shortcut Parse(string text)
    {
        var parts = text.Split('+').Select(part => part.Trim()).ToArray();
        var sequence = new List<Keys>();
        for (int i = 0; i < parts.Length - 1; i++)
        {
            Keys modifier;
            if (!Modifiers.TryGetValue(parts[i], out modifier) || sequence.Contains(modifier)) return null;
            sequence.Add(modifier);
        }
        string last = parts[parts.Length - 1];
        if (last.Length == 1 && last[0] >= '0' && last[0] <= '9') last = "D" + last;
        Keys key;
        if (last.Length == 0 || !char.IsLetter(last[0]) || !last.All(char.IsLetterOrDigit) ||
            !Enum.TryParse(last, true, out key) || !Enum.IsDefined(typeof(Keys), key) ||
            !(key >= Keys.A && key <= Keys.Z || key >= Keys.D0 && key <= Keys.D9 || key >= Keys.F1 && key <= Keys.F24 ||
            key == Keys.Enter || key == Keys.Escape || key == Keys.Space || key == Keys.Tab || key == Keys.Back ||
            key >= Keys.PageUp && key <= Keys.Down || key == Keys.Insert || key == Keys.Delete)) return null;
        sequence.Add(key);
        return new Shortcut(sequence.ToArray(), string.Join("+", parts));
    }

    internal static List<TargetWindow> ListWindows()
    {
        var windows = new List<TargetWindow>();
        uint current = GetCurrentProcessId();
        EnumWindows(delegate(IntPtr window, IntPtr ignored) {
            uint process;
            GetWindowThreadProcessId(window, out process);
            if (process != current && IsWindowVisible(window))
            {
                var title = new StringBuilder(GetWindowTextLength(window) + 1);
                if (GetWindowText(window, title, title.Capacity) > 0 && title.ToString().Trim().Length > 0)
                    windows.Add(new TargetWindow(window, process, title.ToString()));
            }
            return true;
        }, IntPtr.Zero);
        return windows;
    }

    internal static TargetWindow MatchSavedWindow(IEnumerable<TargetWindow> windows, string title, string process)
    {
        if (string.IsNullOrEmpty(title) || string.IsNullOrEmpty(process)) return null;
        var matches = windows.Where(window => window.ToString() == title &&
            string.Equals(window.ProcessName(), process, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    internal static string Send(Shortcut shortcut, TargetWindow target)
    {
        var press = shortcut.Sequence.Select(key => KeyEvent(key, false));
        var release = shortcut.Sequence.Reverse().Select(key => KeyEvent(key, true)).ToArray();
        var input = press.Concat(release).ToArray();
        if (target != null && !target.IsForeground) return "已跳过按键：发送前目标窗口失去焦点。";
        int size = Marshal.SizeOf(typeof(Input));
        uint sent = SendInput((uint)input.Length, input, size);
        if (sent == input.Length) return "已发送按键：" + shortcut.Text;
        if (sent > 0) SendInput((uint)release.Length, release, size);
        return "按键发送失败：Windows 未接受完整输入。";
    }

    static Input KeyEvent(Keys key, bool up)
    {
        bool extended = key >= Keys.PageUp && key <= Keys.Down || key == Keys.Insert || key == Keys.Delete || key == Keys.LWin;
        return new Input { Type = 1, Data = new InputData { Keyboard = new KeyboardInput {
            VirtualKey = (ushort)key, Flags = (up ? 2u : 0u) | (extended ? 1u : 0u)
        } } };
    }

    internal static bool ReadPointer(out Point position) { return GetPhysicalCursorPos(out position); }

    internal static bool IsScreenPoint(Point position)
    {
        var previous = SetThreadDpiAwarenessContext(new IntPtr(-4)); // Per-monitor V2, so monitor coordinates are physical.
        if (previous == IntPtr.Zero) return false;
        try { return MonitorFromPoint(position, 0) != IntPtr.Zero; }
        finally { SetThreadDpiAwarenessContext(previous); }
    }

    internal static void PositionClickMarker(IntPtr window, Point position, int size)
    {
        var previous = SetThreadDpiAwarenessContext(new IntPtr(-4));
        if (previous == IntPtr.Zero) return;
        try { SetWindowPos(window, IntPtr.Zero, position.X - size / 2, position.Y - size / 2, size, size, 0x0014); }
        finally { SetThreadDpiAwarenessContext(previous); }
    }

    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    internal const string ClickSuccess = "已点击屏幕：";

    internal static string Click(Point target)
    {
        if (!IsScreenPoint(target)) return "已跳过点击：坐标不在当前任一屏幕内。";
        if (GetAsyncKeyState(1) < 0) return "已跳过点击：鼠标左键正被按住。";
        var previous = SetThreadDpiAwarenessContext(new IntPtr(-4));
        if (previous == IntPtr.Zero) return "点击失败：无法读取屏幕物理坐标。";
        Rectangle desktop;
        try
        {
            desktop = new Rectangle(GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79));
        }
        finally { SetThreadDpiAwarenessContext(previous); }
        if (!desktop.Contains(target) || desktop.Width > 65536 || desktop.Height > 65536)
            return "点击失败：无法将目标映射到当前桌面。";
        Point actual;
        if (!SetPhysicalCursorPos(target.X, target.Y) || !ReadPointer(out actual) || actual != target)
            return "点击失败：无法将光标定位到目标坐标。";
        // Queue the move and click together so intervening mouse movement cannot redirect them.
        var move = new Input { Data = new InputData { Mouse = new MouseInput {
            X = NormalizeMouseCoordinate(target.X - desktop.Left, desktop.Width),
            Y = NormalizeMouseCoordinate(target.Y - desktop.Top, desktop.Height),
            Flags = 0xC001 // MOVE | VIRTUALDESK | ABSOLUTE
        } } };
        var release = new Input { Data = new InputData { Mouse = new MouseInput { Flags = 4 } } };
        var press = new Input { Data = new InputData { Mouse = new MouseInput { Flags = 2 } } };
        int size = Marshal.SizeOf(typeof(Input));
        uint sent = SendInput(3, new[] { move, press, release }, size);
        if (sent == 3) return string.Format(ClickSuccess + "X {0}，Y {1}", target.X, target.Y);
        if (sent == 2) SendInput(1, new[] { release }, size);
        return "点击失败：Windows 仅接受 " + sent + "/3 个输入事件。请检查目标程序权限。";
    }

    static int NormalizeMouseCoordinate(int offset, int length)
    {
        return (int)((offset * 65536L + length - 1) / length);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Input { internal uint Type; internal InputData Data; }

    [StructLayout(LayoutKind.Explicit)]
    struct InputData
    {
        [FieldOffset(0)] internal KeyboardInput Keyboard;
        [FieldOffset(0)] internal MouseInput Mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct KeyboardInput
    {
        internal ushort VirtualKey, ScanCode;
        internal uint Flags, Time;
        internal UIntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MouseInput
    {
        internal int X, Y;
        internal uint Data, Flags, Time;
        internal UIntPtr ExtraInfo;
    }

    delegate bool EnumWindowCallback(IntPtr window, IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowCallback callback, IntPtr data);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] static extern bool ShowWindowAsync(IntPtr window, int command);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextLength(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr window, StringBuilder text, int length);
    [DllImport("user32.dll")] static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("user32.dll")] static extern bool GetPhysicalCursorPos(out Point position);
    [DllImport("user32.dll")] static extern bool SetPhysicalCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(Point point, uint flags);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    [DllImport("kernel32.dll")] static extern uint GetCurrentProcessId();
}

static class Program
{
    [DllImport("user32.dll")]
    static extern bool SetProcessDPIAware();

    internal static readonly string[] Names = { "系统时间", "淘宝", "拼多多", "茅台官网", "京东" };
    internal static readonly string[] Urls = {
        "", "https://h5api.m.taobao.com/h5/mtop.common.gettimestamp/1.0/?data=%7B%7D",
        "https://mobile.yangkeduo.com/", "https://www.moutai.com.cn/", "https://api.m.jd.com/"
    };
    static readonly HttpClient Client = new HttpClient(new HttpClientHandler {
        AllowAutoRedirect = false, UseCookies = false
    }) { Timeout = TimeSpan.FromSeconds(4) };

    internal sealed class Sample
    {
        public DateTimeOffset Time;
        public long Tick;
        public double Rtt, Uncertainty;
        public DateTimeOffset Now { get { return At(Stopwatch.GetTimestamp()); } }

        internal DateTimeOffset At(long tick)
        {
            return Time.AddTicks((long)((tick - Tick) * ((double)TimeSpan.TicksPerSecond / Stopwatch.Frequency)));
        }

        internal bool IsFresh(long tick)
        {
            return tick >= Tick && tick - Tick < 300L * Stopwatch.Frequency;
        }
    }

    static async Task<Sample> Read(int source)
    {
        string url = Urls[source];
        url += (url.Contains("?") ? "&" : "?") + "clock=" + Guid.NewGuid().ToString("N");
        using (var request = new HttpRequestMessage(source == 1 ? HttpMethod.Get : HttpMethod.Head, url))
        {
            request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true, NoStore = true };
            request.Headers.UserAgent.ParseAdd("PlatformClock/1.0");
            long start = Stopwatch.GetTimestamp();
            using (var response = await Client.SendAsync(request, source == 1 ?
                HttpCompletionOption.ResponseContentRead : HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
            {
                long end = Stopwatch.GetTimestamp();
                double rtt = (end - start) * 1000.0 / Stopwatch.Frequency;
                response.EnsureSuccessStatusCode();
                if (response.Headers.Age.GetValueOrDefault() > TimeSpan.Zero)
                    throw new InvalidOperationException("服务器返回缓存响应");
                DateTimeOffset time;
                if (source == 1)
                {
                    var json = new JavaScriptSerializer().DeserializeObject(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
                    var fields = (Dictionary<string, object>)json;
                    var data = (Dictionary<string, object>)fields["data"];
                    time = DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(Convert.ToString(data["t"], CultureInfo.InvariantCulture), CultureInfo.InvariantCulture));
                    if (response.Headers.Date.HasValue && Math.Abs((time - response.Headers.Date.Value).TotalSeconds) > 5)
                        throw new InvalidOperationException("接口时间与响应时间差异过大");
                }
                else
                {
                    if (!response.Headers.Date.HasValue) throw new InvalidOperationException("响应缺少 Date 时间");
                    time = response.Headers.Date.Value.AddMilliseconds(500);
                }
                return new Sample { Time = time, Tick = start + (end - start) / 2, Rtt = rtt,
                    Uncertainty = (source == 1 ? 1 : 500) + rtt / 2 };
            }
        }
    }

    internal static async Task<Sample> Sync(int source)
    {
        var samples = new List<Sample>();
        Exception failure = null;
        for (int i = 0; i < 3; i++)
        {
            try { samples.Add(await Read(source).ConfigureAwait(false)); }
            catch (Exception ex) { failure = ex; }
            if (i < 2) await Task.Delay(220).ConfigureAwait(false);
        }
        if (samples.Count == 0) throw new InvalidOperationException(failure == null ? "没有有效响应" : failure.Message);
        return samples.OrderBy(s => s.Rtt).First();
    }

    [STAThread]
    static void Main(string[] args)
    {
        if (args.Contains("--probe"))
        {
            var tasks = Enumerable.Range(1, Names.Length - 1).Select(async source => {
                try {
                    var sample = await Sync(source);
                    return string.Format("{0}: {1:HH:mm:ss.fff} UTC+8, RTT {2:F0} ms, ±{3:F0} ms", Names[source],
                        sample.Now.ToOffset(TimeSpan.FromHours(8)), sample.Rtt, sample.Uncertainty);
                } catch (Exception ex) { return Names[source] + ": ERROR " + ex.Message; }
            });
            var lines = Task.WhenAll(tasks).GetAwaiter().GetResult();
            System.IO.File.WriteAllLines(args.Length > 1 ? args[1] : "probe.txt", lines);
            Environment.ExitCode = lines.Any(s => s.Contains(": ERROR")) ? 1 : 0;
            return;
        }
        SetProcessDPIAware();
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new ClockForm());
    }
}

sealed class TimeGridComboBox : ComboBox
{
    const int Columns = 5;
    ToolStripDropDown popup;

    void OpenGrid()
    {
        if (popup != null || Items.Count == 0) return;
        int cellWidth, cellHeight;
        using (var graphics = CreateGraphics())
        {
            cellWidth = (int)Math.Ceiling(36 * graphics.DpiX / 96);
            cellHeight = (int)Math.Ceiling(26 * graphics.DpiY / 96);
        }
        var anchor = RectangleToScreen(ClientRectangle);
        var work = Screen.FromRectangle(anchor).WorkingArea;
        int rows = (Items.Count + Columns - 1) / Columns;
        int below = work.Bottom - anchor.Bottom - 2;
        int above = anchor.Top - work.Top - 2;
        bool placeBelow = rows * cellHeight <= below || below >= above;
        int visibleRows = Math.Max(1, Math.Min(rows, (placeBelow ? below : above) / cellHeight));
        int width = Columns * cellWidth + (visibleRows < rows ? SystemInformation.VerticalScrollBarWidth : 0);
        int height = visibleRows * cellHeight;
        var list = new Panel {
            AutoScroll = true, AutoScrollMinSize = new Size(Columns * cellWidth, rows * cellHeight),
            Size = new Size(width, height), BackColor = SystemColors.Window
        };
        var cells = new Button[Items.Count];
        var dropDown = new ToolStripDropDown { AutoSize = true, Padding = new Padding(1), BackColor = SystemColors.ControlDark };
        popup = dropDown;
        dropDown.Items.Add(new ToolStripControlHost(list) { AutoSize = false, Margin = Padding.Empty, Size = list.Size });
        dropDown.Closed += delegate {
            popup = null;
            if (IsHandleCreated) BeginInvoke((Action)dropDown.Dispose);
        };
        for (int index = 0; index < cells.Length; index++)
        {
            int value = index;
            bool selected = value == SelectedIndex;
            var cell = new Button {
                Text = GetItemText(Items[value]), Font = Font, TabIndex = value,
                Bounds = new Rectangle(value % Columns * cellWidth, value / Columns * cellHeight, cellWidth, cellHeight),
                AccessibleName = AccessibleName + " " + GetItemText(Items[value]),
                FlatStyle = FlatStyle.Flat, BackColor = selected ? SystemColors.Highlight : SystemColors.Window,
                ForeColor = selected ? SystemColors.HighlightText : SystemColors.WindowText
            };
            cell.FlatAppearance.BorderSize = 0;
            cell.Click += delegate { SelectedIndex = value; CloseGrid(); };
            cell.PreviewKeyDown += delegate(object sender, PreviewKeyDownEventArgs e) {
                if (e.KeyCode == Keys.Left || e.KeyCode == Keys.Right || e.KeyCode == Keys.Up || e.KeyCode == Keys.Down ||
                    e.KeyCode == Keys.Home || e.KeyCode == Keys.End || e.KeyCode == Keys.Enter || e.KeyCode == Keys.Escape)
                    e.IsInputKey = true;
            };
            cell.KeyDown += delegate(object sender, KeyEventArgs e) {
                int next = value;
                switch (e.KeyCode)
                {
                    case Keys.Left: next--; break;
                    case Keys.Right: next++; break;
                    case Keys.Up: next -= Columns; break;
                    case Keys.Down: next += Columns; break;
                    case Keys.Home: next = 0; break;
                    case Keys.End: next = cells.Length - 1; break;
                    case Keys.Enter: cell.PerformClick(); break;
                    case Keys.Escape: CloseGrid(); break;
                    default: return;
                }
                e.SuppressKeyPress = true;
                if (next != value) FocusCell(list, cells[Math.Max(0, Math.Min(next, cells.Length - 1))]);
            };
            cells[index] = cell;
            list.Controls.Add(cell);
        }
        dropDown.Show(new Point(Math.Max(work.Left, Math.Min(anchor.Left, work.Right - width - 2)),
            placeBelow ? anchor.Bottom : anchor.Top - height - 2));
        FocusCell(list, cells[Math.Max(0, SelectedIndex)]);
    }

    static void FocusCell(Panel list, Button cell)
    {
        list.ScrollControlIntoView(cell);
        cell.Focus();
    }

    void CloseGrid()
    {
        if (popup != null) popup.Close();
        Focus();
    }

    protected override bool ProcessCmdKey(ref Message message, Keys keyData)
    {
        if (keyData == Keys.F4 || keyData == (Keys.Alt | Keys.Down) || keyData == Keys.Space || keyData == Keys.Enter)
        {
            OpenGrid();
            return true;
        }
        return base.ProcessCmdKey(ref message, keyData);
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == 0x0201 || message.Msg == 0x0203 || (message.Msg == 0x014F && message.WParam != IntPtr.Zero))
        {
            Focus();
            OpenGrid();
            message.Result = new IntPtr(1);
            return;
        }
        base.WndProc(ref message);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && popup != null) popup.Close();
        base.Dispose(disposing);
    }
}

sealed class ClockForm : Form
{
    sealed class ClickMarker : Form
    {
        readonly Timer animation;
        readonly Stopwatch elapsed = new Stopwatch();
        internal bool IsPulse { get { return animation != null; } }

        internal ClickMarker(Point target, bool pulse = false)
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = Color.Magenta;
            TransparencyKey = BackColor;
            DesktopKeys.PositionClickMarker(Handle, target, pulse ? 53 : 27);
            if (pulse)
            {
                animation = new Timer { Interval = 16 };
                animation.Tick += delegate {
                    if (elapsed.ElapsedMilliseconds >= 280) Close();
                    else Invalidate();
                };
                Shown += delegate { elapsed.Start(); animation.Start(); };
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && animation != null) animation.Dispose();
            base.Dispose(disposing);
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                // Layered transparent windows pass mouse input to the windows beneath them.
                parameters.ExStyle |= 0x080800A8; // NOACTIVATE | LAYERED | TOOLWINDOW | TRANSPARENT | TOPMOST
                return parameters;
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            float diameter = IsPulse ? 19 + 26 * Math.Min(1f, elapsed.ElapsedMilliseconds / 280f) : 19;
            var ring = new RectangleF((ClientSize.Width - 1 - diameter) / 2, (ClientSize.Height - 1 - diameter) / 2,
                diameter, diameter);
            using (var outline = new Pen(Color.Black, 4))
            using (var highlight = new Pen(Color.Gold, 2))
            {
                e.Graphics.DrawEllipse(outline, ring);
                e.Graphics.DrawEllipse(highlight, ring);
            }
        }
    }

    sealed class PointPicker : Form
    {
        readonly Timer read = new Timer { Interval = 25 };
        readonly Label coordinates = new Label();
        internal Point Selection { get; private set; }

        internal PointPicker()
        {
            Text = "取屏幕坐标";
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(355, 112);
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedToolWindow;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = Background;
            AddLabel(this, coordinates, "", 16, 8, 323, 46, 16, TextColor);
            AddLabel(this, new Label(), "移动光标取点，按 Enter 确认、Esc 取消。", 16, 58, 323, 35, 10, Muted);
            read.Tick += delegate { ReadCoordinates(); };
            Shown += delegate { ReadCoordinates(); read.Start(); };
        }

        void ReadCoordinates()
        {
            Point position;
            coordinates.Text = DesktopKeys.ReadPointer(out position)
                ? string.Format("X {0}   Y {1}", position.X, position.Y) : "无法读取当前光标坐标";
        }

        protected override bool ProcessCmdKey(ref Message message, Keys keyData)
        {
            if (keyData == Keys.Enter)
            {
                Point position;
                if (DesktopKeys.ReadPointer(out position) && DesktopKeys.IsScreenPoint(position))
                {
                    Selection = position;
                    DialogResult = DialogResult.OK;
                }
                return true;
            }
            if (keyData == Keys.Escape)
            {
                DialogResult = DialogResult.Cancel;
                return true;
            }
            return base.ProcessCmdKey(ref message, keyData);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) read.Dispose();
            base.Dispose(disposing);
        }
    }

    sealed class BufferedClockLabel : Label
    {
        string displayedTime = "";

        public BufferedClockLabel()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.Opaque | ControlStyles.ResizeRedraw, true);
            AutoSize = false;
        }

        public override string Text
        {
            get { return displayedTime; }
            set
            {
                if (displayedTime == value) return;
                displayedTime = value;
                Invalidate();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(BackColor);
            TextRenderer.DrawText(e.Graphics, displayedTime, Font, ClientRectangle, ForeColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        }
    }

    sealed class ReminderWindow : Form
    {
        readonly Timer dismiss = new Timer { Interval = 10000 };

        internal ReminderWindow()
        {
            dismiss.Tick += delegate { Close(); };
            Shown += delegate { dismiss.Start(); };
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                // WinForms focuses a Form shown with the managed TopMost property.
                parameters.ExStyle |= 0x08000000 | 0x00000008; // WS_EX_NOACTIVATE | WS_EX_TOPMOST
                return parameters;
            }
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == 0x0021) // WM_MOUSEACTIVATE
            {
                message.Result = new IntPtr(3); // MA_NOACTIVATE
                return;
            }
            base.WndProc(ref message);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) dismiss.Dispose();
            base.Dispose(disposing);
        }
    }

    sealed class OverlayCloseButton : Button
    {
        protected override void OnPaint(PaintEventArgs e)
        {
            bool hover = ClientRectangle.Contains(PointToClient(Cursor.Position));
            e.Graphics.Clear(hover ? Background : BackColor);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            float x = (ClientSize.Width - 1) / 2f;
            float y = (ClientSize.Height - 1) / 2f;
            float radius = ClientSize.Height * 0.22f;
            using (var pen = new Pen(ForeColor, ClientSize.Height * 0.09f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                e.Graphics.DrawLine(pen, x - radius, y - radius, x + radius, y + radius);
                e.Graphics.DrawLine(pen, x - radius, y + radius, x + radius, y - radius);
            }
            if (Focused && ShowFocusCues)
                ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(ClientRectangle, -2, -2));
        }
    }

    static readonly Color Background = Color.FromArgb(18, 25, 36);
    static readonly Color PanelColor = Color.FromArgb(28, 39, 55);
    static readonly Color TextColor = Color.FromArgb(234, 242, 251);
    static readonly Color Muted = Color.FromArgb(170, 193, 217);
    static readonly Color InputError = Color.FromArgb(255, 145, 145);
    readonly ComboBox sources = new ComboBox();
    readonly Label clock = new BufferedClockLabel();
    readonly Label clockCaption = new Label();
    readonly Label status = new Label();
    readonly Label detail = new Label();
    readonly Label activityStatus = new Label();
    readonly Label activityMessage = new Label();
    readonly DateTimePicker activityDate = new DateTimePicker();
    readonly ComboBox dateMode = new ComboBox();
    readonly ComboBox hours = new TimeGridComboBox();
    readonly ComboBox minutes = new TimeGridComboBox();
    readonly ComboBox seconds = new TimeGridComboBox();
    readonly ComboBox offsetMode = new ComboBox();
    readonly TextBox offsetMilliseconds = new TextBox();
    readonly Label actualTarget = new Label();
    readonly ComboBox early = new ComboBox();
    readonly Button start = new Button();
    readonly Button cancel = new Button();
    readonly ComboBox actionMode = new ComboBox();
    readonly Panel programOptions = new Panel();
    readonly Panel keyOptions = new Panel();
    readonly Panel clickOptions = new Panel();
    readonly CheckBox showClickMarker = new CheckBox();
    ClickMarker clickMarker;
    readonly TextBox barkUrl = new TextBox();
    readonly Button testBark = new Button();
    readonly Label barkStatus = new Label();
    readonly Button saveConfig = new Button();
    readonly TextBox clickX = new TextBox();
    readonly TextBox clickY = new TextBox();
    readonly TextBox programPath = new TextBox();
    readonly TextBox programArguments = new TextBox();
    readonly TextBox shortcutInput = new TextBox();
    readonly CheckBox activateWindow = new CheckBox();
    readonly ComboBox targetWindow = new ComboBox();
    readonly NumericUpDown focusLead = new NumericUpDown();
    readonly Button refreshWindows = new Button();
    readonly Button testShortcut = new Button();
    readonly Label actionStatus = new Label();
    readonly Button sync = new Button();
    readonly Button floatButton = new Button();
    readonly Timer timer = new Timer { Interval = 15 };
    readonly Timer refresh = new Timer { Interval = 120000 };
    readonly Func<int, Task<Program.Sample>> sampleSource;
    readonly string settingsPath;
    Program.Sample calibration;
    Countdown activity;
    ArrivalAction arrivalAction;
    Form overlay;
    Form reminder;
    Label overlayClock;
    Label overlayCountdown;
    Label overlayStatus;
    Rectangle? overlayBounds;
    bool legacyOverlayBounds;
    Size overlayMinimum;
    int overlayStatusHeight;
    int overlayCountdownHeight;
    int source;
    int requestId;
    DateTimeOffset? syncedAt;
    bool synchronizing;
    bool syncFailed;
    bool suspended;
    bool changingSource;
    DateTime previewDate;
    string savedWindowTitle, savedWindowProcess;
    bool closing;
    float layoutScale = 1;
    static readonly int[] EarlySeconds = { 0, 10, 30, 60 };
    const string SettingsPath = @"Software\PlatformClock";
    const int OptionsTop = 429;
    const int ButtonsTop = 431;
    const string BarkHint = "留空不发送，填写后在提前提醒时推送";
    Uri legacyBarkEndpoint;
    string legacyBarkUrl;
    Uri activityBarkEndpoint;
    string activityBarkKey;
    readonly Func<Uri, string, DateTimeOffset?, Task<string>> sendBark;

    public ClockForm() : this(Program.Sync, SettingsPath) { }

    internal ClockForm(Func<int, Task<Program.Sample>> sampleSource, string settingsPath,
        Func<Uri, string, DateTimeOffset?, Task<string>> sendBark = null)
    {
        this.sampleSource = sampleSource;
        this.settingsPath = settingsPath;
        this.sendBark = sendBark ?? Bark.Send;
        Text = "平台时钟";
        Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(558, ButtonsTop + 98);
        AutoScroll = true;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Background;
        ForeColor = TextColor;
        Font = new Font("Microsoft YaHei UI", 10);
        AddLabel(this, new Label(), "平台时钟", 24, 8, 150, 28, 14, TextColor);
        AddLabel(this, clockCaption, "北京时间 · UTC+8", 305, 8, 229, 28, 9, Muted);
        clockCaption.TextAlign = ContentAlignment.MiddleRight;
        AddLabel(this, clock, "", 24, 39, 510, 61, 34, TextColor);
        clock.Font = new Font("Consolas", 34);
        clock.BackColor = PanelColor;
        clock.TextAlign = ContentAlignment.MiddleCenter;
        AddLabel(this, new Label(), "时间源", 24, 107, 63, 30, 10, Muted);
        sources.SetBounds(90, 109, 134, 26);
        sources.DropDownStyle = ComboBoxStyle.DropDownList;
        sources.AccessibleName = "时间源";
        sources.Items.AddRange(Program.Names);
        Controls.Add(sources);
        SetupButton(sync, "立即同步", 238, 107, 132, height: 30);
        SetupButton(floatButton, "开启悬浮窗", 384, 107, 150, height: 30);
        AddLabel(this, status, "", 24, 140, 510, 21, 10, TextColor);
        AddLabel(this, detail, "", 24, 161, 510, 20, 9, Muted);
        AddLabel(this, new Label(), "活动日期", 24, 188, 78, 28, 10, Muted);
        dateMode.DropDownStyle = ComboBoxStyle.DropDownList;
        dateMode.Items.AddRange(new object[] { "当天", "指定日期" });
        dateMode.SelectedIndex = 0;
        dateMode.AccessibleName = "活动日期模式";
        dateMode.SetBounds(108, 190, 143, 26);
        Controls.Add(dateMode);
        activityDate.Format = DateTimePickerFormat.Custom;
        activityDate.CustomFormat = "yyyy-MM-dd";
        activityDate.AccessibleName = "活动日期（北京时间）";
        activityDate.SetBounds(261, 190, 143, 26);
        activityDate.Enabled = false;
        activityDate.Visible = false;
        Controls.Add(activityDate);
        AddLabel(this, new Label(), "活动时间", 24, 219, 78, 28, 10, Muted);
        BuildTimePart(hours, "时", 108, 24);
        BuildTimePart(minutes, "分", 196, 60);
        BuildTimePart(seconds, "秒", 284, 60);
        AddLabel(this, new Label(), "北京时间", 385, 219, 145, 28, 10, Muted);
        BuildOffsetOptions();
        AddLabel(this, new Label(), "提前提醒", 24, 307, 78, 28, 10, Muted);
        early.DropDownStyle = ComboBoxStyle.DropDownList;
        early.AccessibleName = "提前提醒";
        early.Items.AddRange(new object[] { "关闭", "10 秒", "30 秒", "1 分钟" });
        early.SelectedIndex = 2;
        early.SetBounds(108, 309, 143, 26);
        Controls.Add(early);
        AddLabel(this, new Label(), "Bark设备ID", 24, 338, 82, 28, 10, Muted);
        barkUrl.AccessibleName = "Bark设备ID";
        barkUrl.TextChanged += delegate {
            legacyBarkEndpoint = null;
            legacyBarkUrl = null;
            barkStatus.Text = BarkHint;
        };
        barkUrl.SetBounds(108, 340, 312, 26);
        Controls.Add(barkUrl);
        SetupButton(testBark, "试发", 429, 338, 105, height: 27);
        testBark.Click += async delegate { await TestBark(); };
        AddLabel(this, barkStatus, BarkHint, 108, 366, 426, 20, 9, Muted);
        BuildActionOptions();
        SetupButton(saveConfig, "保存配置", 24, ButtonsTop, 135, height: 30);
        SetupButton(start, "开始倒计时", 222, ButtonsTop, 150, height: 30);
        SetupButton(cancel, "取消活动", 384, ButtonsTop, 150, height: 30);
        AddLabel(this, activityStatus, "", 24, ButtonsTop + 34, 510, 26, 14, TextColor);
        AddLabel(this, activityMessage, "", 24, ButtonsTop + 61, 510, 33, 10, Muted);
        AddLabel(this, actionStatus, "", 24, ButtonsTop + 95, 510, 33, 10, Muted);
        actionStatus.Visible = false;
        var initial = DateTimeOffset.UtcNow.ToOffset(Countdown.BeijingOffset);
        previewDate = initial.Date;
        activityDate.Value = initial.Date;
        hours.SelectedIndex = initial.Hour;
        minutes.SelectedIndex = initial.Minute;
        seconds.SelectedIndex = initial.Second;
        dateMode.SelectedIndexChanged += delegate {
            activityDate.Visible = activityDate.Enabled = dateMode.SelectedIndex == 1;
            UpdateTargetPreview();
        };
        activityDate.ValueChanged += delegate { UpdateTargetPreview(); };
        foreach (var part in new[] { hours, minutes, seconds }) part.SelectedIndexChanged += delegate { UpdateTargetPreview(); };
        using (var key = Registry.CurrentUser.OpenSubKey(settingsPath))
        {
            int saved = key == null ? 0 : ReadInt(key, "Source");
            source = sources.SelectedIndex = Math.Max(0, Math.Min(saved, Program.Names.Length - 1));
            if (key != null) RestoreActivitySettings(key);
            if (key != null && ReadInt(key, "OverlayWidth") > 0 && ReadInt(key, "OverlayHeight") > 0)
            {
                overlayBounds = new Rectangle(ReadInt(key, "OverlayX"), ReadInt(key, "OverlayY"),
                    ReadInt(key, "OverlayWidth"), ReadInt(key, "OverlayHeight"));
                legacyOverlayBounds = ReadInt(key, "OverlayLayout") == 0;
            }
        }
        UpdateTargetPreview();
        actionMode.SelectedIndexChanged += delegate { LayoutActionOptions(); };
        sources.SelectedIndexChanged += async delegate { await ChangeSource(); };
        sync.Click += async delegate { await Synchronize(); };
        floatButton.Click += delegate { ToggleOverlay(); };
        start.Click += delegate { StartActivity(); };
        saveConfig.Click += delegate { SaveActivitySettings(); };
        cancel.Click += delegate { ClearActivity(); RenderClock(); };
        timer.Tick += delegate { RenderClock(); };
        refresh.Tick += async delegate { await Synchronize(); };
        Shown += async delegate {
            using (var graphics = CreateGraphics()) layoutScale = graphics.DpiX / 96f;
            LayoutActionOptions();
            timer.Start();
            refresh.Start();
            RenderClock();
            if (actionMode.SelectedIndex == (int)ArrivalAction.Mode.Keys && activateWindow.Checked && targetWindow.SelectedIndex < 0)
                SetActivityMessage("请重新选择目标窗口。", true);
            await Synchronize();
        };
        FormClosing += ConfirmExit;
        FormClosed += delegate {
            closing = true;
            HideClickMarker();
            if (reminder != null) reminder.Close();
            if (overlay != null) overlay.Close();
            timer.Dispose();
            refresh.Dispose();
        };
    }

    void BuildTimePart(ComboBox part, string unit, int x, int count)
    {
        part.DropDownStyle = ComboBoxStyle.DropDownList;
        part.AccessibleName = "活动时间" + unit;
        part.Items.AddRange(Enumerable.Range(0, count).Select(n => n.ToString("00", CultureInfo.InvariantCulture)).ToArray());
        part.SelectedIndex = 0;
        part.SetBounds(x, 221, 60, 26);
        Controls.Add(part);
        AddLabel(this, new Label(), unit, x + 63, 219, 23, 28, 10, Muted);
    }

    static int ReadInt(RegistryKey key, string name)
    {
        object value = key.GetValue(name);
        return value is int ? (int)value : 0;
    }

    static string Setting(Dictionary<string, object> fields, string name, string fallback = "")
    {
        object value;
        return fields.TryGetValue(name, out value) && value is string ? (string)value : fallback;
    }

    static void RestoreChoice(Dictionary<string, object> fields, string name, ComboBox box)
    {
        int index;
        if (int.TryParse(Setting(fields, name), NumberStyles.None, CultureInfo.InvariantCulture, out index) && index < box.Items.Count)
            box.SelectedIndex = index;
    }

    void RestoreActivitySettings(RegistryKey key)
    {
        var json = key.GetValue("ActivitySettings") as string;
        if (string.IsNullOrEmpty(json)) return;
        Dictionary<string, object> fields;
        try { fields = new JavaScriptSerializer().DeserializeObject(json) as Dictionary<string, object>; }
        catch (ArgumentException) { return; }
        catch (InvalidOperationException) { return; }
        if (fields == null) return;
        DateTime date;
        if (DateTime.TryParseExact(Setting(fields, "date"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date) &&
            date >= activityDate.MinDate && date <= activityDate.MaxDate) activityDate.Value = date;
        RestoreChoice(fields, "dateMode", dateMode);
        RestoreChoice(fields, "hour", hours);
        RestoreChoice(fields, "minute", minutes);
        RestoreChoice(fields, "second", seconds);
        RestoreChoice(fields, "early", early);
        RestoreChoice(fields, "action", actionMode);
        RestoreChoice(fields, "offsetMode", offsetMode);
        long amount;
        string offset = Setting(fields, "offset");
        if (long.TryParse(offset, NumberStyles.None, CultureInfo.InvariantCulture, out amount) && amount <= long.MaxValue / TimeSpan.TicksPerMillisecond)
            offsetMilliseconds.Text = offset;
        DateTimeOffset restoredTarget;
        string offsetError;
        if (!TryActivityTarget(previewDate, out restoredTarget, out offsetError)) offsetMilliseconds.Text = "0";
        programPath.Text = Setting(fields, "program");
        programArguments.Text = Setting(fields, "arguments");
        string shortcut = Setting(fields, "shortcut");
        if (DesktopKeys.Parse(shortcut) != null) shortcutInput.Text = shortcut;
        int number;
        if (int.TryParse(Setting(fields, "x"), out number)) clickX.Text = number.ToString(CultureInfo.InvariantCulture);
        if (int.TryParse(Setting(fields, "y"), out number)) clickY.Text = number.ToString(CultureInfo.InvariantCulture);
        showClickMarker.Checked = Setting(fields, "showClickMarker") != "0";
        if (int.TryParse(Setting(fields, "lead"), out number) && number >= focusLead.Minimum && number <= focusLead.Maximum)
            focusLead.Value = number;
        savedWindowTitle = Setting(fields, "windowTitle");
        savedWindowProcess = Setting(fields, "windowProcess");
        activateWindow.Checked = Setting(fields, "activate") == "1";
        string credential = Setting(fields, "barkProtected");
        if (credential.Length == 0) return;
        try
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(credential), null, DataProtectionScope.CurrentUser);
            string url = Encoding.UTF8.GetString(bytes);
            Uri endpoint;
            string deviceKey;
            if (Bark.IsDeviceId(url)) barkUrl.Text = url;
            else if (Bark.TryParse(url, out endpoint, out deviceKey))
            {
                barkUrl.Text = deviceKey;
                if (endpoint != Bark.OfficialEndpoint)
                {
                    legacyBarkEndpoint = endpoint;
                    legacyBarkUrl = url;
                    barkStatus.Text = "沿用已保存的自建服务 · 修改 ID 后使用官方服务";
                }
            }
            else if (url.Trim().TrimEnd('/') == Bark.DefaultUrl.TrimEnd('/')) return;
            else SetActivityMessage("请重新录入 Bark 设备 ID。", true);
        }
        catch (FormatException) { SetActivityMessage("请重新录入 Bark 设备 ID。", true); }
        catch (CryptographicException) { SetActivityMessage("请重新录入 Bark 设备 ID。", true); }
    }

    void SaveActivitySettings()
    {
        Uri endpoint;
        string deviceKey;
        if (!ReadBark(out endpoint, out deviceKey, true)) return;
        DateTimeOffset target;
        string error;
        if (!TryActivityTarget(previewDate, out target, out error))
        {
            SetActivityMessage("保存失败：" + error, true);
            return;
        }
        var fields = new Dictionary<string, string> {
            { "dateMode", dateMode.SelectedIndex.ToString() }, { "date", activityDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) },
            { "hour", hours.SelectedIndex.ToString() }, { "minute", minutes.SelectedIndex.ToString() }, { "second", seconds.SelectedIndex.ToString() },
            { "early", early.SelectedIndex.ToString() }, { "action", actionMode.SelectedIndex.ToString() },
            { "offsetMode", offsetMode.SelectedIndex.ToString() }, { "offset", offsetMilliseconds.Text.Trim() },
            { "program", programPath.Text }, { "arguments", programArguments.Text }, { "shortcut", shortcutInput.Text },
            { "x", clickX.Text }, { "y", clickY.Text }, { "lead", focusLead.Value.ToString(CultureInfo.InvariantCulture) },
            { "showClickMarker", showClickMarker.Checked ? "1" : "0" },
            { "activate", activateWindow.Checked ? "1" : "0" }, { "windowTitle", savedWindowTitle },
            { "windowProcess", savedWindowProcess }
        };
        try
        {
            if (endpoint != null)
                fields["barkProtected"] = Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(legacyBarkUrl ?? deviceKey), null,
                    DataProtectionScope.CurrentUser));
            using (var key = Registry.CurrentUser.CreateSubKey(settingsPath))
                key.SetValue("ActivitySettings", new JavaScriptSerializer().Serialize(fields));
            SetActivityMessage("活动配置已保存。");
        }
        catch (CryptographicException) { SetActivityMessage("保存失败：无法加密 Bark 配置。", true); }
        catch (UnauthorizedAccessException) { SetActivityMessage("保存失败：无法写入本地配置。", true); }
        catch (IOException) { SetActivityMessage("保存失败：无法写入本地配置。", true); }
        catch (System.Security.SecurityException) { SetActivityMessage("保存失败：无法写入本地配置。", true); }
    }

    bool ReadBark(out Uri endpoint, out string key, bool saving = false)
    {
        endpoint = null;
        key = null;
        string value = barkUrl.Text.Trim();
        if (value.Length == 0) return true;
        if (legacyBarkEndpoint != null || Bark.IsDeviceId(value))
        {
            endpoint = legacyBarkEndpoint ?? Bark.OfficialEndpoint;
            key = value;
            return true;
        }
        SetActivityMessage((saving ? "保存失败：" : "") + "请输入 Bark 设备 ID，或留空。", true);
        return false;
    }

    async Task TestBark()
    {
        Uri endpoint;
        string key;
        if (!ReadBark(out endpoint, out key)) return;
        if (endpoint == null)
        {
            SetActivityMessage("请先输入 Bark 设备 ID。", true);
            return;
        }
        SetActivityMessage("");
        testBark.Enabled = false;
        barkStatus.Text = "正在试发 Bark 通知…";
        string outcome = await sendBark(endpoint, key, null);
        if (closing) return;
        testBark.Enabled = true;
        barkStatus.Text = "试发 · " + outcome;
    }

    static void AddLabel(Control parent, Label label, string text, int x, int y, int w, int h, int size, Color color)
    {
        label.Text = text;
        label.ForeColor = color;
        label.Font = new Font("Microsoft YaHei UI", size);
        label.SetBounds(x, y, w, h);
        label.TextAlign = ContentAlignment.MiddleLeft;
        parent.Controls.Add(label);
    }

    void SetupButton(Button button, string text, int x, int y, int width, Control parent = null, int height = 35)
    {
        button.Text = text;
        button.SetBounds(x, y, width, height);
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderColor = Color.FromArgb(77, 110, 145);
        button.BackColor = PanelColor;
        (parent ?? this).Controls.Add(button);
    }

    void BuildActionOptions()
    {
        AddLabel(this, new Label(), "到点动作", 24, 390, 78, 28, 10, Muted);
        actionMode.SetBounds(108, 392, 200, 26);
        actionMode.AccessibleName = "到点动作";
        actionMode.DropDownStyle = ComboBoxStyle.DropDownList;
        actionMode.Items.AddRange(new object[] { "桌面提醒", "运行本机程序", "发送按键", "点击屏幕" });
        actionMode.SelectedIndex = 0;
        Controls.Add(actionMode);

        programOptions.SetBounds(24, OptionsTop, 510, 57);
        programOptions.Visible = false;
        AddLabel(programOptions, new Label(), "程序路径", 0, 0, 78, 27, 10, Muted);
        programPath.AccessibleName = "程序路径";
        programPath.SetBounds(84, 2, 312, 25);
        programOptions.Controls.Add(programPath);
        var browse = new Button();
        SetupButton(browse, "浏览…", 405, 0, 105, programOptions, 27);
        browse.Click += delegate {
            using (var dialog = new OpenFileDialog { Filter = "Windows 程序 (*.exe)|*.exe", CheckFileExists = true })
                if (dialog.ShowDialog(this) == DialogResult.OK) programPath.Text = dialog.FileName;
        };
        AddLabel(programOptions, new Label(), "可选参数", 0, 30, 78, 27, 10, Muted);
        programArguments.AccessibleName = "程序参数";
        programArguments.SetBounds(84, 32, 426, 25);
        programOptions.Controls.Add(programArguments);
        Controls.Add(programOptions);

        keyOptions.SetBounds(24, OptionsTop, 510, 87);
        keyOptions.Visible = false;
        AddLabel(keyOptions, new Label(), "按键", 0, 0, 78, 27, 10, Muted);
        shortcutInput.AccessibleName = "按键或组合键";
        shortcutInput.SetBounds(84, 2, 132, 25);
        keyOptions.Controls.Add(shortcutInput);
        AddLabel(keyOptions, new Label(), "例如 F7 或 Ctrl+F7", 226, 0, 174, 27, 9, Muted);
        SetupButton(testShortcut, "试发一次", 405, 0, 105, keyOptions, 27);
        testShortcut.Click += async delegate { await TestShortcut(); };
        activateWindow.Text = "激活指定窗口";
        activateWindow.SetBounds(84, 30, 140, 27);
        keyOptions.Controls.Add(activateWindow);
        AddLabel(keyOptions, new Label(), "提前（秒）", 236, 30, 93, 27, 10, Muted);
        focusLead.AccessibleName = "窗口激活提前秒数";
        focusLead.SetBounds(332, 32, 64, 25);
        focusLead.Maximum = 10;
        focusLead.Value = 1;
        keyOptions.Controls.Add(focusLead);
        targetWindow.AccessibleName = "目标窗口";
        targetWindow.DropDownStyle = ComboBoxStyle.DropDownList;
        targetWindow.SetBounds(84, 62, 312, 25);
        targetWindow.SelectedIndexChanged += delegate {
            var window = targetWindow.SelectedItem as DesktopKeys.TargetWindow;
            if (window == null) return;
            savedWindowTitle = window.ToString();
            savedWindowProcess = window.ProcessName();
        };
        keyOptions.Controls.Add(targetWindow);
        SetupButton(refreshWindows, "刷新窗口", 405, 60, 105, keyOptions, 27);
        refreshWindows.Click += delegate { PopulateWindows(); };
        activateWindow.CheckedChanged += delegate { SetWindowOptions(); };
        Controls.Add(keyOptions);
        SetWindowOptions();

        clickOptions.SetBounds(24, OptionsTop, 510, 58);
        clickOptions.Visible = false;
        AddLabel(clickOptions, new Label(), "屏幕坐标", 0, 0, 78, 27, 10, Muted);
        AddLabel(clickOptions, new Label(), "X", 84, 0, 17, 27, 10, Muted);
        AddLabel(clickOptions, new Label(), "Y", 227, 0, 17, 27, 10, Muted);
        clickX.AccessibleName = "屏幕 X 坐标";
        clickY.AccessibleName = "屏幕 Y 坐标";
        clickX.SetBounds(104, 2, 106, 25);
        clickY.SetBounds(247, 2, 106, 25);
        clickOptions.Controls.Add(clickX);
        clickOptions.Controls.Add(clickY);
        var pick = new Button { Name = "pickPoint" };
        SetupButton(pick, "取点…", 405, 0, 105, clickOptions, 27);
        pick.Click += delegate { PickScreenPoint(); };
        AddLabel(clickOptions, new Label(), "物理像素坐标，可输入负数。", 84, 28, 178, 21, 9, Muted);
        showClickMarker.Text = "显示点击标记";
        showClickMarker.Checked = true;
        showClickMarker.ForeColor = ForeColor;
        showClickMarker.SetBounds(263, 28, 138, 21);
        showClickMarker.CheckedChanged += delegate { UpdateClickMarker(); };
        clickOptions.Controls.Add(showClickMarker);
        var trial = new Button { Name = "testClick" };
        SetupButton(trial, "试点一次", 405, 30, 105, clickOptions, 27);
        trial.Click += async delegate {
            var action = ReadAction(ArrivalAction.Mode.Click);
            if (action == null) return;
            SetActivityMessage("");
            trial.Enabled = false;
            var outcome = await action.Execute(() => !closing);
            SetActionStatus("试点 · " + outcome);
            // Let the queued click pass before the trial button can handle another click.
            await Task.Delay(250);
            if (!closing) trial.Enabled = true;
        };
        Controls.Add(clickOptions);

    }

    void BuildOffsetOptions()
    {
        AddLabel(this, new Label(), "时间偏移", 24, 250, 78, 28, 10, Muted);
        offsetMode.SetBounds(108, 252, 143, 26);
        offsetMode.AccessibleName = "时间偏移方向";
        offsetMode.DropDownStyle = ComboBoxStyle.DropDownList;
        offsetMode.Items.AddRange(new object[] { "无偏移", "提前", "延迟" });
        offsetMode.SelectedIndex = 0;
        offsetMilliseconds.SetBounds(261, 252, 112, 26);
        offsetMilliseconds.AccessibleName = "时间偏移毫秒数";
        offsetMilliseconds.Text = "0";
        offsetMilliseconds.Enabled = false;
        Controls.Add(offsetMode);
        Controls.Add(offsetMilliseconds);
        AddLabel(this, new Label(), "毫秒", 385, 250, 145, 28, 10, Muted);
        AddLabel(this, actualTarget, "", 24, 281, 510, 23, 10, TextColor);
        offsetMode.SelectedIndexChanged += delegate {
            offsetMilliseconds.Enabled = offsetMode.SelectedIndex != 0;
            UpdateTargetPreview();
        };
        offsetMilliseconds.TextChanged += delegate { UpdateTargetPreview(); };
    }

    void PickScreenPoint()
    {
        using (var picker = new PointPicker())
        {
            if (picker.ShowDialog(this) != DialogResult.OK) return;
            clickX.Text = picker.Selection.X.ToString(CultureInfo.InvariantCulture);
            clickY.Text = picker.Selection.Y.ToString(CultureInfo.InvariantCulture);
        }
    }

    void LayoutActionOptions()
    {
        var mode = (ArrivalAction.Mode)actionMode.SelectedIndex;
        programOptions.Visible = mode == ArrivalAction.Mode.Program;
        keyOptions.Visible = mode == ArrivalAction.Mode.Keys;
        clickOptions.Visible = mode == ArrivalAction.Mode.Click;
        bool optionsVisible = mode != ArrivalAction.Mode.Reminder;
        actionStatus.Visible = optionsVisible || actionStatus.Text.Length > 0;
        var options = mode == ArrivalAction.Mode.Program ? programOptions : mode == ArrivalAction.Mode.Keys ? keyOptions :
            mode == ArrivalAction.Mode.Click ? clickOptions : null;
        int scrollY = AutoScrollPosition.Y;
        int buttonTop = options == null ? (int)Math.Round(ButtonsTop * layoutScale) + scrollY
            : options.Bottom + (int)Math.Round(6 * layoutScale);
        saveConfig.Top = start.Top = cancel.Top = buttonTop;
        activityStatus.Top = buttonTop + (int)Math.Round(34 * layoutScale);
        activityMessage.Top = buttonTop + (int)Math.Round(61 * layoutScale);
        actionStatus.Top = buttonTop + (int)Math.Round(95 * layoutScale);
        var work = Screen.FromControl(this).WorkingArea;
        int nonClient = Height - ClientSize.Height;
        int height = (actionStatus.Visible ? actionStatus.Bottom : activityMessage.Bottom) - scrollY +
            (int)Math.Round(4 * layoutScale) + nonClient;
        int width = (int)Math.Round(558 * layoutScale) + Width - ClientSize.Width;
        width = Math.Min(width, work.Width);
        height = Math.Min(height, work.Height);
        Bounds = new Rectangle(Math.Max(work.Left, Math.Min(Left, work.Right - width)),
            Math.Max(work.Top, Math.Min(Top, work.Bottom - height)), width, height);
    }

    void SetWindowOptions()
    {
        focusLead.Enabled = targetWindow.Enabled = refreshWindows.Enabled = activateWindow.Checked;
        if (activateWindow.Checked) PopulateWindows();
    }

    void PopulateWindows()
    {
        var selected = targetWindow.SelectedItem as DesktopKeys.TargetWindow;
        var windows = DesktopKeys.ListWindows();
        targetWindow.Items.Clear();
        targetWindow.Items.AddRange(windows.ToArray());
        if (selected != null)
            targetWindow.SelectedIndex = windows.FindIndex(window => window.Handle == selected.Handle && window.ProcessId == selected.ProcessId);
        if (targetWindow.SelectedIndex < 0)
            targetWindow.SelectedItem = DesktopKeys.MatchSavedWindow(windows, savedWindowTitle, savedWindowProcess);
    }

    async Task ChangeSource()
    {
        int selected = sources.SelectedIndex;
        if (changingSource || selected < 0 || selected == source) return;
        if (activity != null && activity.Pending && MessageBox.Show(this,
            "切换时间源会结束当前活动。是否结束活动并切换？", "切换时间源",
            MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            changingSource = true;
            sources.SelectedIndex = source;
            changingSource = false;
            return;
        }
        ClearActivity();
        source = selected;
        ++requestId;
        calibration = null;
        syncedAt = null;
        synchronizing = false;
        syncFailed = false;
        using (var key = Registry.CurrentUser.CreateSubKey(settingsPath))
            key.SetValue("Source", source);
        RenderClock();
        await Synchronize();
    }

    async Task Synchronize()
    {
        if (source == 0 || synchronizing || suspended || closing) return;
        int current = ++requestId;
        synchronizing = true;
        RenderClock();
        try
        {
            var sample = await sampleSource(source);
            if (closing || current != requestId) return;
            if (activity != null && !ReferenceTime().HasValue) activity.Update(null);
            calibration = sample;
            syncedAt = sample.Now.ToOffset(Countdown.BeijingOffset);
            syncFailed = false;
        }
        catch (Exception)
        {
            if (closing || current != requestId) return;
            syncFailed = true;
        }
        finally
        {
            if (!closing && current == requestId)
            {
                synchronizing = false;
                RenderClock();
            }
        }
    }

    DateTimeOffset? ReferenceTime()
    {
        if (source == 0) return DateTimeOffset.UtcNow;
        long tick = Stopwatch.GetTimestamp();
        if (!suspended && calibration != null && calibration.IsFresh(tick)) return calibration.At(tick);
        return null;
    }

    void StartActivity()
    {
        var now = ReferenceTime();
        if (!now.HasValue)
        {
            SetActivityMessage("请等待当前时间源校准成功后再开始。", true);
            return;
        }
        DateTimeOffset target;
        string error;
        if (!TryActivityTarget(now.Value.ToOffset(Countdown.BeijingOffset).Date, out target, out error))
        {
            SetActivityMessage(error, true);
            return;
        }
        if (target <= now.Value)
        {
            SetActivityMessage("实际到点必须晚于当前北京时间。请调整日期、时间或偏移。", true);
            return;
        }
        Uri barkEndpoint;
        string barkKey;
        if (!ReadBark(out barkEndpoint, out barkKey)) return;
        var action = ReadAction((ArrivalAction.Mode)actionMode.SelectedIndex);
        if (action == null) return;
        ClearActivity();
        activity = new Countdown(source, target, EarlySeconds[early.SelectedIndex], now.Value);
        UpdateTargetPreview();
        arrivalAction = action;
        activityBarkEndpoint = barkEndpoint;
        activityBarkKey = barkKey;
        if (action.Kind == ArrivalAction.Mode.Program)
            SetActionStatus("到点将运行：" + Path.GetFileName(action.Path));
        if (action.Kind == ArrivalAction.Mode.Keys)
            SetActionStatus("到点将发送：" + action.Shortcut.Text + (action.Window == null ? "" : " · " + action.Window));
        if (action.Kind == ArrivalAction.Mode.Click)
            SetActionStatus(string.Format("到点将点击：X {0}，Y {1}", action.ClickPoint.X, action.ClickPoint.Y));
        RenderClock();
    }

    bool TryActivityTarget(DateTime today, out DateTimeOffset target, out string error)
    {
        var time = new TimeSpan(hours.SelectedIndex, minutes.SelectedIndex, seconds.SelectedIndex);
        var original = Countdown.BeijingTarget(dateMode.SelectedIndex == 0 ? today : activityDate.Value, time);
        return Countdown.TryOffset(original, (Countdown.OffsetMode)offsetMode.SelectedIndex, offsetMilliseconds.Text, out target, out error);
    }

    void UpdateTargetPreview()
    {
        DateTimeOffset target;
        string error;
        bool valid = TryActivityTarget(previewDate, out target, out error);
        if (activity != null && activity.Pending) { target = activity.Target; valid = true; }
        actualTarget.Text = valid
            ? "实际到点 · " + target.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) + "（北京时间）"
            : "实际到点 · 请检查偏移";
    }

    ArrivalAction ReadAction(ArrivalAction.Mode mode)
    {
        var action = new ArrivalAction(mode);
        if (mode == ArrivalAction.Mode.Program)
        {
            string path = programPath.Text.Trim().Trim('"');
            if (!File.Exists(path) || !Path.IsPathRooted(path) || Path.GetPathRoot(path).Length < 3 ||
                !string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase))
            {
                SetActivityMessage("请选择一个存在的 .exe 程序，并使用完整路径。", true);
                return null;
            }
            action.Path = path;
            action.Arguments = programArguments.Text;
        }
        if (mode == ArrivalAction.Mode.Keys)
        {
            action.Shortcut = DesktopKeys.Parse(shortcutInput.Text);
            if (action.Shortcut == null)
            {
                SetActivityMessage("请输入单键或组合键，例如 F7、Ctrl+F7。", true);
                return null;
            }
            if (activateWindow.Checked)
            {
                action.Window = targetWindow.SelectedItem as DesktopKeys.TargetWindow;
                if (action.Window == null)
                {
                    SetActivityMessage("请先选择目标窗口，或取消「激活指定窗口」。", true);
                    return null;
                }
                action.LeadSeconds = (int)focusLead.Value;
            }
        }
        if (mode == ArrivalAction.Mode.Click)
        {
            int x, y;
            if (!int.TryParse(clickX.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out x) ||
                !int.TryParse(clickY.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out y))
            {
                SetActivityMessage("请输入有效的整数 X、Y 坐标，或使用取点。", true);
                return null;
            }
            action.ClickPoint = new Point(x, y);
            if (!DesktopKeys.IsScreenPoint(action.ClickPoint))
            {
                SetActivityMessage("点击坐标不在当前任一屏幕内。", true);
                return null;
            }
        }
        return action;
    }

    async Task TestShortcut()
    {
        var action = ReadAction(ArrivalAction.Mode.Keys);
        if (action == null) return;
        SetActivityMessage("");
        testShortcut.Enabled = false;
        var outcome = await action.Execute(() => !closing);
        if (closing) return;
        testShortcut.Enabled = true;
        if (outcome != null) SetActionStatus("试发 · " + outcome);
    }

    void SetActionStatus(string message)
    {
        actionStatus.Text = message;
        if (actionMode.SelectedIndex == (int)ArrivalAction.Mode.Reminder) LayoutActionOptions();
    }

    void ClearActivity()
    {
        HideClickMarker();
        activity = null;
        activityBarkEndpoint = null;
        activityBarkKey = null;
        barkStatus.Text = BarkHint;
        UpdateTargetPreview();
        arrivalAction = null;
        SetActivityMessage("");
        SetActionStatus("");
        if (reminder != null) reminder.Close();
    }

    void UpdateClickMarker()
    {
        if (showClickMarker.Checked && !closing && clickMarker != null && clickMarker.IsPulse && !clickMarker.IsDisposed)
            return;
        if (!showClickMarker.Checked || closing || activity == null || !activity.Pending ||
            arrivalAction == null || arrivalAction.Kind != ArrivalAction.Mode.Click)
        {
            HideClickMarker();
            return;
        }
        if (clickMarker == null && DesktopKeys.IsScreenPoint(arrivalAction.ClickPoint))
        {
            clickMarker = new ClickMarker(arrivalAction.ClickPoint);
            clickMarker.Show();
        }
    }

    void HideClickMarker()
    {
        if (clickMarker == null) return;
        clickMarker.Dispose();
        clickMarker = null;
    }

    void SetActivityMessage(string message, bool error = false)
    {
        activityMessage.ForeColor = error ? InputError : Muted;
        activityMessage.Text = message;
    }

    void ConfirmExit(object sender, FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing && activity != null && activity.Pending)
            e.Cancel = MessageBox.Show(this, "退出会取消当前活动。是否退出？", "退出平台时钟",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes;
    }

    protected override void WndProc(ref Message message)
    {
        const int PowerBroadcast = 0x0218;
        const int DisplayChange = 0x007E;
        const int Suspend = 0x0004;
        const int ResumeAutomatic = 0x0012;
        if (message.Msg == PowerBroadcast && !closing)
        {
            int powerEvent = message.WParam.ToInt32();
            if (powerEvent == Suspend || powerEvent == ResumeAutomatic)
            {
                suspended = powerEvent == Suspend;
                if (source > 0)
                {
                    ++requestId;
                    calibration = null;
                    synchronizing = false;
                    RenderClock();
                    if (!suspended) BeginInvoke((Action)(async delegate { await Synchronize(); }));
                }
            }
        }
        base.WndProc(ref message);
        if (message.Msg == DisplayChange && overlay != null) KeepOverlayVisible();
    }

    void RenderClock()
    {
        var reference = ReferenceTime();
        var now = (reference ?? DateTimeOffset.UtcNow).ToOffset(Countdown.BeijingOffset);
        if (previewDate != now.Date)
        {
            previewDate = now.Date;
            UpdateTargetPreview();
        }
        clock.Text = now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
        clockCaption.Text = reference.HasValue ? "北京时间 · UTC+8" : "北京时间 · UTC+8 · 本机";
        bool network = source > 0;
        string state = !network ? "本机" : !reference.HasValue ? "等待校准" : syncFailed ? "旧校准" : "已校准";
        string sourceState = Program.Names[source] + " · " + state;
        status.Text = sourceState + (syncedAt.HasValue ? string.Format(" · 上次成功 {0:HH:mm:ss}", syncedAt.Value) : "") +
            (synchronizing ? " · 校准中" : !reference.HasValue && syncFailed ? " · 校准失败" : "");
        detail.Text = !network ? "显示精度取决于系统校时和屏幕刷新率。" :
            (source == 1 ? "毫秒级时间戳" : "秒级 HTTP Date") +
            (reference.HasValue ? string.Format(" · 采样估算误差 ±{0:F0} ms", Math.Ceiling(calibration.Uncertainty)) : "");
        sync.Enabled = network && !synchronizing && !suspended;

        bool resuming = activity != null && activity.State == Countdown.Phase.Waiting;
        var result = activity == null || activity.Source != source ? Countdown.Result.None : activity.Update(reference);
        if (result == Countdown.Result.Due || result == Countdown.Result.RecoveredDue) UpdateTargetPreview();
        string value = activity == null ? clock.Text : activity.Display(reference);
        activityStatus.Text = activity == null ? "" : activity.State == Countdown.Phase.Running ? "剩余 " + value :
            activity.State == Countdown.Phase.Waiting ? "等待校准 · 提醒暂停" : value;
        start.Text = activity == null ? "开始倒计时" : "重新开始";
        cancel.Enabled = activity != null;
        if (overlayClock != null)
        {
            bool counting = activity != null && activity.Pending;
            bool countdownRowChanged = (overlayCountdown.Text.Length > 0) != counting;
            overlayClock.Text = clock.Text;
            overlayCountdown.Text = counting ? "剩余 " + value : "";
            string issue = !counting ? "" : !reference.HasValue ? "本机 · 等待校准（暂停）" : syncFailed ? "旧校准" : "";
            if (countdownRowChanged || overlayStatus.Text != issue)
            {
                overlayStatus.Text = issue;
                overlayCountdown.Visible = counting;
                overlayStatus.Visible = issue.Length > 0;
                KeepOverlayVisible();
            }
        }
        bool clickDue = result == Countdown.Result.Due && arrivalAction != null && arrivalAction.Kind == ArrivalAction.Mode.Click;
        UpdateClickMarker();
        if (clickDue && reminder != null) reminder.Close();
        if (result != Countdown.Result.None && !clickDue) ShowReminder(result);
        if (result == Countdown.Result.Early && !resuming && activityBarkEndpoint != null)
            SendEarlyBark(activity, activityBarkEndpoint, activityBarkKey);
        if (arrivalAction != null)
        {
            var current = arrivalAction;
            Func<bool> stillCurrent = result == Countdown.Result.Due ? (Func<bool>)(() => !closing && current == arrivalAction) : null;
            var attempt = current.Advance(activity, reference, result, stillCurrent);
            if (attempt != null) ReportAction(current, attempt);
        }
        if (clickDue) ShowReminderAfterClick(activity);
    }

    async void SendEarlyBark(Countdown current, Uri endpoint, string key)
    {
        barkStatus.Text = "正在发送 Bark 提前通知…";
        string outcome = await sendBark(endpoint, key, current.Target);
        if (!closing && current == activity) barkStatus.Text = outcome;
    }

    async void ShowReminderAfterClick(Countdown current)
    {
        // Give the queued mouse click time to reach the screen before a topmost reminder can cover its point.
        await Task.Delay(50);
        if (!closing && current == activity) ShowReminder(Countdown.Result.Due);
    }

    async void ReportAction(ArrivalAction current, Task<string> attempt)
    {
        string outcome = await attempt;
        if (closing || current != arrivalAction || outcome == null) return;
        SetActionStatus(outcome);
        if (current.Kind == ArrivalAction.Mode.Click && showClickMarker.Checked &&
            outcome.StartsWith(DesktopKeys.ClickSuccess, StringComparison.Ordinal))
        {
            clickMarker = new ClickMarker(current.ClickPoint, pulse: true);
            clickMarker.Show();
        }
    }

    void ShowReminder(Countdown.Result result)
    {
        if (reminder != null) reminder.Close();
        string title = result == Countdown.Result.Early ? "活动即将开始" :
            result == Countdown.Result.RecoveredDue ? "校准恢复后提醒 · 活动已到点" : "活动已到点";
        string target = string.Format("北京时间 {0:yyyy-MM-dd HH:mm:ss.fff}", activity.Target);
        SetActivityMessage(title + " · " + target);
        var window = new ReminderWindow {
            Text = title, ShowInTaskbar = false, StartPosition = FormStartPosition.Manual,
            FormBorderStyle = FormBorderStyle.FixedToolWindow, BackColor = Background, ForeColor = TextColor,
            AutoScaleDimensions = new SizeF(96, 96), AutoScaleMode = AutoScaleMode.Dpi,
            ClientSize = new Size(352, 96)
        };
        AddLabel(window, new Label(), title, 16, 8, 320, 37, 14, TextColor);
        AddLabel(window, new Label(), target, 16, 48, 320, 33, 10, Muted);
        window.FormClosed += delegate { reminder = null; };
        var area = Screen.FromControl(overlay ?? this).WorkingArea;
        window.PerformAutoScale();
        window.Location = new Point(Math.Max(area.Left, area.Right - window.Width - 16),
            Math.Max(area.Top, area.Bottom - window.Height - 16));
        reminder = window;
        window.Show();
        SystemSounds.Exclamation.Play();
    }

    void ToggleOverlay()
    {
        if (overlay != null) { overlay.Close(); return; }
        float scale;
        using (var graphics = CreateGraphics()) scale = graphics.DpiX / 96f;
        int closeWidth = (int)(26 * scale);
        overlayCountdownHeight = (int)(26 * scale);
        overlayStatusHeight = (int)(22 * scale);
        int gripSize = (int)(13 * scale);
        overlayMinimum = new Size((int)(170 * scale), (int)(32 * scale));
        int initialWidth = (int)(188 * scale);
        var area = Screen.FromControl(this).WorkingArea;
        var preferred = overlayBounds ?? new Rectangle(area.Right - initialWidth - 24, area.Top + 28, initialWidth, overlayMinimum.Height);
        // The former minimum height was automatic. Keep larger saved heights and all saved widths.
        if (legacyOverlayBounds && preferred.Height == (int)(58 * scale)) preferred.Height = overlayMinimum.Height;
        legacyOverlayBounds = false;
        overlayBounds = preferred;
        overlay = new Form {
            Text = "平台时钟 · 悬浮窗", TopMost = true, ShowInTaskbar = false,
            FormBorderStyle = FormBorderStyle.None, BackColor = PanelColor, StartPosition = FormStartPosition.Manual,
            AutoScaleMode = AutoScaleMode.None
        };
        overlay.Bounds = preferred;
        var overlayFont = new Font("Consolas", 13);
        var countdownFont = new Font("Consolas", 11);
        var statusFont = new Font("Microsoft YaHei UI", 9);
        overlayClock = new BufferedClockLabel {
            BackColor = PanelColor, ForeColor = TextColor, Font = overlayFont };
        overlayCountdown = new BufferedClockLabel { Visible = false,
            BackColor = PanelColor, ForeColor = Color.FromArgb(90, 230, 211), Font = countdownFont };
        overlayStatus = new BufferedClockLabel { Visible = false,
            BackColor = PanelColor, ForeColor = Muted, Font = statusFont };
        KeepOverlayVisible();
        var close = new OverlayCloseButton { Text = "\u00D7",
            FlatStyle = FlatStyle.Flat, BackColor = PanelColor, ForeColor = TextColor, Font = Font,
            AccessibleName = "关闭悬浮窗" };
        close.FlatAppearance.BorderSize = 0;
        close.Click += delegate { overlay.Close(); };
        Point origin = Point.Empty;
        Point dragStart = Point.Empty;
        MouseEventHandler beginDrag = delegate(object sender, MouseEventArgs e) {
            if (e.Button != MouseButtons.Left) return;
            dragStart = overlay.Location;
            origin = new Point(Cursor.Position.X - overlay.Left, Cursor.Position.Y - overlay.Top);
            ((Control)sender).Capture = true;
        };
        MouseEventHandler drag = delegate(object sender, MouseEventArgs e) {
            if (((Control)sender).Capture && e.Button == MouseButtons.Left)
                overlay.Location = new Point(Cursor.Position.X - origin.X, Cursor.Position.Y - origin.Y);
        };
        MouseEventHandler endDrag = delegate(object sender, MouseEventArgs e) {
            if (e.Button != MouseButtons.Left) return;
            ((Control)sender).Capture = false;
            if (overlay.Location != dragStart)
            {
                var bounds = overlayBounds.Value;
                bounds.Location = overlay.Location;
                overlayBounds = bounds;
            }
            KeepOverlayVisible();
            SaveOverlayBounds();
        };
        foreach (var label in new[] { overlayClock, overlayCountdown, overlayStatus })
        {
            label.MouseDown += beginDrag;
            label.MouseMove += drag;
            label.MouseUp += endDrag;
        }
        overlay.Controls.Add(overlayClock);
        overlay.Controls.Add(overlayCountdown);
        overlay.Controls.Add(overlayStatus);
        overlay.Controls.Add(close);
        var grip = new Panel {
            Cursor = Cursors.SizeNWSE, BackColor = PanelColor,
            AccessibleName = "缩放悬浮窗"
        };
        grip.Paint += delegate(object sender, PaintEventArgs e) {
            using (var pen = new Pen(Muted))
            {
                int end = gripSize - 3;
                e.Graphics.DrawLine(pen, 3, end, end, 3);
                e.Graphics.DrawLine(pen, 7, end, end, 7);
            }
        };
        Point resizeStart = Point.Empty;
        Rectangle startBounds = Rectangle.Empty;
        grip.MouseDown += delegate(object sender, MouseEventArgs e) {
            if (e.Button != MouseButtons.Left) return;
            resizeStart = Cursor.Position;
            startBounds = overlayBounds.Value;
            grip.Capture = true;
        };
        grip.MouseMove += delegate(object sender, MouseEventArgs e) {
            if (!grip.Capture || e.Button != MouseButtons.Left) return;
            Point pointer = Cursor.Position;
            var work = Screen.FromPoint(startBounds.Location).WorkingArea;
            var resized = startBounds;
            resized.Width = Math.Max(overlayMinimum.Width, Math.Min(work.Right - startBounds.X, startBounds.Width + pointer.X - resizeStart.X));
            resized.Height = Math.Max(overlayMinimum.Height, Math.Min(work.Bottom - startBounds.Y, startBounds.Height + pointer.Y - resizeStart.Y));
            overlayBounds = resized;
            KeepOverlayVisible();
        };
        grip.MouseUp += delegate(object sender, MouseEventArgs e) {
            if (e.Button != MouseButtons.Left) return;
            grip.Capture = false;
            SaveOverlayBounds();
        };
        overlay.Controls.Add(grip);
        grip.BringToFront();
        EventHandler layoutOverlay = delegate {
            int contentWidth = overlay.ClientSize.Width - closeWidth;
            int contentHeight = overlay.ClientSize.Height;
            int countdownHeight = overlayCountdown.Text.Length > 0 ? overlayCountdownHeight : 0;
            int statusHeight = overlayStatus.Text.Length > 0 ? overlayStatusHeight : 0;
            int clockHeight = Math.Max(0, contentHeight - countdownHeight - statusHeight);
            overlayClock.SetBounds(0, 0, contentWidth, clockHeight);
            overlayCountdown.SetBounds(0, clockHeight, contentWidth, countdownHeight);
            overlayStatus.SetBounds(0, clockHeight + countdownHeight, contentWidth, statusHeight);
            close.SetBounds(contentWidth, 0, closeWidth, (int)(32 * scale) - gripSize);
            grip.SetBounds(overlay.ClientSize.Width - gripSize, contentHeight - gripSize, gripSize, gripSize);
            float points = Math.Max(10, Math.Min(contentWidth / scale * 0.09f, clockHeight / scale * 0.45f));
            points = (float)Math.Round(points * 2) / 2;
            if (overlayFont.Size == points) return;
            var previous = overlayFont;
            overlayFont = new Font("Consolas", points);
            overlayClock.Font = overlayFont;
            previous.Dispose();
        };
        overlay.ClientSizeChanged += layoutOverlay;
        overlayCountdown.VisibleChanged += layoutOverlay;
        overlayStatus.VisibleChanged += layoutOverlay;
        layoutOverlay(overlay, EventArgs.Empty);
        overlay.Disposed += delegate { overlayFont.Dispose(); countdownFont.Dispose(); statusFont.Dispose(); };
        overlay.FormClosed += delegate {
            overlay.ClientSizeChanged -= layoutOverlay;
            overlayCountdown.VisibleChanged -= layoutOverlay;
            overlayStatus.VisibleChanged -= layoutOverlay;
            SaveOverlayBounds();
            overlay = null;
            overlayClock = null;
            overlayCountdown = null;
            overlayStatus = null;
            floatButton.Text = "开启悬浮窗";
        };
        floatButton.Text = "关闭悬浮窗";
        RenderClock();
        overlay.Show();
    }

    void KeepOverlayVisible()
    {
        if (overlayStatus == null) return;
        var areas = Screen.AllScreens.Select(screen => screen.WorkingArea);
        var fallback = Screen.FromControl(this).WorkingArea;
        var preferred = FitOverlay(overlayBounds.Value, overlayMinimum, areas, fallback);
        overlayBounds = preferred;
        var minimum = overlayMinimum;
        if (overlayCountdown.Text.Length > 0) minimum.Height += overlayCountdownHeight;
        if (overlayStatus.Text.Length > 0) minimum.Height += overlayStatusHeight;
        overlay.MinimumSize = minimum;
        overlay.Bounds = FitOverlay(preferred, minimum, areas, fallback);
    }

    internal static Rectangle FitOverlay(Rectangle bounds, Size minimum, IEnumerable<Rectangle> areas, Rectangle fallback)
    {
        Rectangle best = fallback;
        long bestOverlap = 0;
        foreach (var area in areas)
        {
            var intersection = Rectangle.Intersect(bounds, area);
            long overlap = (long)intersection.Width * intersection.Height;
            if (overlap <= bestOverlap) continue;
            best = area;
            bestOverlap = overlap;
        }
        int width = Math.Min(best.Width, Math.Max(minimum.Width, bounds.Width));
        int height = Math.Min(best.Height, Math.Max(minimum.Height, bounds.Height));
        int x = Math.Max(best.Left, Math.Min(bounds.X, best.Right - width));
        int y = Math.Max(best.Top, Math.Min(bounds.Y, best.Bottom - height));
        return new Rectangle(x, y, width, height);
    }

    void SaveOverlayBounds()
    {
        var bounds = overlayBounds.Value;
        using (var key = Registry.CurrentUser.CreateSubKey(settingsPath))
        {
            key.SetValue("OverlayX", bounds.X);
            key.SetValue("OverlayY", bounds.Y);
            key.SetValue("OverlayWidth", bounds.Width);
            key.SetValue("OverlayHeight", bounds.Height);
            key.SetValue("OverlayLayout", 1);
        }
    }
}

