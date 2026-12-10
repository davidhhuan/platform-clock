using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Linq;
using System.Media;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;
using System.Collections.Generic;

[assembly: AssemblyVersion("1.1.0.0")]
[assembly: AssemblyFileVersion("1.1.0.0")]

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

    internal Countdown(int source, DateTimeOffset target, int earlySeconds, DateTimeOffset now)
    {
        if (target <= now) throw new ArgumentOutOfRangeException("target");
        Source = source;
        Target = target;
        earlyAt = target.AddSeconds(-earlySeconds);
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

sealed class ClockForm : Form
{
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
        protected override bool ShowWithoutActivation { get { return true; } }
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
    readonly DateTimePicker activityTime = new DateTimePicker();
    readonly ComboBox early = new ComboBox();
    readonly Button start = new Button();
    readonly Button cancel = new Button();
    readonly Button sync = new Button();
    readonly Button floatButton = new Button();
    readonly Timer timer = new Timer { Interval = 15 };
    readonly Timer refresh = new Timer { Interval = 120000 };
    readonly Func<int, Task<Program.Sample>> sampleSource;
    readonly string settingsPath;
    Program.Sample calibration;
    Countdown activity;
    Form overlay;
    Form reminder;
    Label overlayClock;
    Label overlayStatus;
    Rectangle? overlayBounds;
    bool legacyOverlayBounds;
    Size overlayMinimum;
    int overlayStatusHeight;
    int source;
    int requestId;
    DateTimeOffset? syncedAt;
    bool synchronizing;
    bool syncFailed;
    bool suspended;
    bool changingSource;
    bool dateEdited;
    bool settingDate;
    bool closing;
    static readonly int[] EarlySeconds = { 0, 10, 30, 60 };
    const string SettingsPath = @"Software\PlatformClock";

    public ClockForm() : this(Program.Sync, SettingsPath) { }

    internal ClockForm(Func<int, Task<Program.Sample>> sampleSource, string settingsPath)
    {
        this.sampleSource = sampleSource;
        this.settingsPath = settingsPath;
        Text = "平台时钟";
        Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(558, 495);
        AutoScroll = true;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Background;
        ForeColor = TextColor;
        Font = new Font("Microsoft YaHei UI", 10);
        AddLabel(this, new Label(), "平台时钟", 24, 16, 510, 32, 16, TextColor);
        AddLabel(this, clockCaption, "北京时间 · UTC+8", 26, 52, 500, 25, 10, Muted);
        AddLabel(this, clock, "", 24, 83, 510, 86, 39, TextColor);
        clock.Font = new Font("Consolas", 39);
        clock.BackColor = PanelColor;
        clock.TextAlign = ContentAlignment.MiddleCenter;
        AddLabel(this, new Label(), "时间源", 24, 190, 63, 32, 10, Muted);
        sources.SetBounds(90, 191, 134, 30);
        sources.DropDownStyle = ComboBoxStyle.DropDownList;
        sources.AccessibleName = "时间源";
        sources.Items.AddRange(Program.Names);
        Controls.Add(sources);
        SetupButton(sync, "立即同步", 238, 189, 132);
        SetupButton(floatButton, "开启悬浮窗", 384, 189, 150);
        AddLabel(this, status, "", 26, 237, 508, 26, 10, TextColor);
        AddLabel(this, detail, "", 26, 265, 508, 26, 9, Muted);
        AddLabel(this, new Label(), "活动时间", 24, 310, 78, 30, 10, Muted);
        activityDate.Format = DateTimePickerFormat.Custom;
        activityDate.CustomFormat = "yyyy-MM-dd";
        activityDate.AccessibleName = "活动日期（北京时间）";
        activityDate.SetBounds(108, 312, 143, 28);
        activityTime.Format = DateTimePickerFormat.Custom;
        activityTime.CustomFormat = "HH:mm:ss";
        activityTime.AccessibleName = "活动时刻（北京时间）";
        activityTime.ShowUpDown = true;
        activityTime.SetBounds(261, 312, 112, 28);
        Controls.Add(activityDate);
        Controls.Add(activityTime);
        AddLabel(this, new Label(), "北京时间", 385, 310, 145, 30, 10, Muted);
        AddLabel(this, new Label(), "提前提醒", 24, 354, 78, 30, 10, Muted);
        early.DropDownStyle = ComboBoxStyle.DropDownList;
        early.AccessibleName = "提前提醒";
        early.Items.AddRange(new object[] { "关闭", "10 秒", "30 秒", "1 分钟" });
        early.SelectedIndex = 2;
        early.SetBounds(108, 354, 143, 30);
        Controls.Add(early);
        SetupButton(start, "开始倒计时", 384, 350, 150);
        AddLabel(this, activityStatus, "", 24, 396, 349, 37, 15, TextColor);
        SetupButton(cancel, "取消活动", 384, 396, 150);
        AddLabel(this, activityMessage, "", 24, 438, 510, 44, 10, Muted);
        var initial = DateTimeOffset.UtcNow.ToOffset(Countdown.BeijingOffset);
        activityDate.Value = initial.Date;
        activityTime.Value = initial.DateTime;
        activityDate.ValueChanged += delegate { if (!settingDate) dateEdited = true; };
        using (var key = Registry.CurrentUser.OpenSubKey(settingsPath))
        {
            int saved = key == null ? 0 : ReadInt(key, "Source");
            source = sources.SelectedIndex = Math.Max(0, Math.Min(saved, Program.Names.Length - 1));
            if (key != null && ReadInt(key, "OverlayWidth") > 0 && ReadInt(key, "OverlayHeight") > 0)
            {
                overlayBounds = new Rectangle(ReadInt(key, "OverlayX"), ReadInt(key, "OverlayY"),
                    ReadInt(key, "OverlayWidth"), ReadInt(key, "OverlayHeight"));
                legacyOverlayBounds = ReadInt(key, "OverlayLayout") == 0;
            }
        }
        sources.SelectedIndexChanged += async delegate { await ChangeSource(); };
        sync.Click += async delegate { await Synchronize(); };
        floatButton.Click += delegate { ToggleOverlay(); };
        start.Click += delegate { StartActivity(); };
        cancel.Click += delegate { ClearActivity(); RenderClock(); };
        timer.Tick += delegate { RenderClock(); };
        refresh.Tick += async delegate { await Synchronize(); };
        Shown += async delegate {
            var work = Screen.FromControl(this).WorkingArea;
            if (Width > work.Width || Height > work.Height)
                Bounds = new Rectangle(Math.Max(Left, work.Left), Math.Max(Top, work.Top),
                    Math.Min(Width, work.Width), Math.Min(Height, work.Height));
            timer.Start();
            refresh.Start();
            RenderClock();
            await Synchronize();
        };
        FormClosing += ConfirmExit;
        FormClosed += delegate {
            closing = true;
            if (reminder != null) reminder.Close();
            if (overlay != null) overlay.Close();
            timer.Dispose();
            refresh.Dispose();
        };
    }

    static int ReadInt(RegistryKey key, string name)
    {
        object value = key.GetValue(name);
        return value is int ? (int)value : 0;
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

    void SetupButton(Button button, string text, int x, int y, int width)
    {
        button.Text = text;
        button.SetBounds(x, y, width, 35);
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderColor = Color.FromArgb(77, 110, 145);
        button.BackColor = PanelColor;
        Controls.Add(button);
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
        var target = Countdown.BeijingTarget(activityDate.Value, activityTime.Value.TimeOfDay -
            TimeSpan.FromTicks(activityTime.Value.Ticks % TimeSpan.TicksPerSecond));
        if (target <= now.Value)
        {
            SetActivityMessage("活动时间必须晚于当前北京时间。若活动在午夜后，请选择次日日期。", true);
            return;
        }
        ClearActivity();
        dateEdited = true;
        activity = new Countdown(source, target, EarlySeconds[early.SelectedIndex], now.Value);
        RenderClock();
    }

    void ClearActivity()
    {
        activity = null;
        SetActivityMessage("");
        if (reminder != null) reminder.Close();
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
        if (!dateEdited && activityDate.Value.Date != now.Date)
        {
            settingDate = true;
            activityDate.Value = now.Date;
            settingDate = false;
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

        var result = activity == null || activity.Source != source ? Countdown.Result.None : activity.Update(reference);
        string value = activity == null ? clock.Text : activity.Display(reference);
        activityStatus.Text = activity == null ? "" : activity.State == Countdown.Phase.Running ? "剩余 " + value :
            activity.State == Countdown.Phase.Waiting ? "等待校准 · 提醒暂停" : value;
        start.Text = activity == null ? "开始倒计时" : "重新开始";
        cancel.Enabled = activity != null;
        if (overlayClock != null)
        {
            bool counting = activity != null && activity.Pending;
            overlayClock.Text = counting ? value : clock.Text;
            string issue = !counting ? "" : !reference.HasValue ? "等待校准 · 提醒暂停" : syncFailed ? "旧校准" : "";
            if (overlayStatus.Text != issue)
            {
                overlayStatus.Text = issue;
                overlayStatus.Visible = issue.Length > 0;
                KeepOverlayVisible();
            }
        }
        if (result != Countdown.Result.None) ShowReminder(result);
    }

    void ShowReminder(Countdown.Result result)
    {
        if (reminder != null) reminder.Close();
        string title = result == Countdown.Result.Early ? "活动即将开始" :
            result == Countdown.Result.RecoveredDue ? "校准恢复后提醒 · 活动已到点" : "活动已到点";
        string target = string.Format("北京时间 {0:yyyy-MM-dd HH:mm:ss}", activity.Target);
        SetActivityMessage(title + " · " + target);
        var window = new ReminderWindow {
            Text = title, TopMost = true, ShowInTaskbar = false, StartPosition = FormStartPosition.Manual,
            FormBorderStyle = FormBorderStyle.FixedToolWindow, BackColor = Background, ForeColor = TextColor,
            AutoScaleDimensions = new SizeF(96, 96), AutoScaleMode = AutoScaleMode.Dpi,
            ClientSize = new Size(352, 96)
        };
        AddLabel(window, new Label(), title, 16, 8, 320, 37, 14, TextColor);
        AddLabel(window, new Label(), target, 16, 48, 320, 33, 10, Muted);
        window.FormClosed += delegate { reminder = null; };
        var area = Screen.FromControl(overlay ?? this).WorkingArea;
        window.Load += delegate {
            window.Location = new Point(Math.Max(area.Left, area.Right - window.Width - 16),
                Math.Max(area.Top, area.Bottom - window.Height - 16));
        };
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
        var statusFont = new Font("Microsoft YaHei UI", 9);
        overlayClock = new BufferedClockLabel {
            BackColor = PanelColor, ForeColor = TextColor, Font = overlayFont };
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
        foreach (var label in new[] { overlayClock, overlayStatus })
        {
            label.MouseDown += beginDrag;
            label.MouseMove += drag;
            label.MouseUp += endDrag;
        }
        overlay.Controls.Add(overlayClock);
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
            int statusHeight = overlayStatus.Text.Length > 0 ? overlayStatusHeight : 0;
            int clockHeight = contentHeight - statusHeight;
            overlayClock.SetBounds(0, 0, contentWidth, clockHeight);
            overlayStatus.SetBounds(0, clockHeight, contentWidth, statusHeight);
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
        overlayStatus.VisibleChanged += layoutOverlay;
        layoutOverlay(overlay, EventArgs.Empty);
        overlay.Disposed += delegate { overlayFont.Dispose(); statusFont.Dispose(); };
        overlay.FormClosed += delegate {
            overlay.ClientSizeChanged -= layoutOverlay;
            overlayStatus.VisibleChanged -= layoutOverlay;
            SaveOverlayBounds();
            overlay = null;
            overlayClock = null;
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

