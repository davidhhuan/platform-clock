using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;
using System.Collections.Generic;

[assembly: AssemblyVersion("1.0.7.0")]
[assembly: AssemblyFileVersion("1.0.7.0")]

static class Program
{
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
        public DateTimeOffset Now { get { return Time.AddSeconds((Stopwatch.GetTimestamp() - Tick) / (double)Stopwatch.Frequency); } }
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
                TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        }
    }

    static readonly Color Background = Color.FromArgb(18, 25, 36);
    static readonly Color PanelColor = Color.FromArgb(28, 39, 55);
    static readonly Color TextColor = Color.FromArgb(234, 242, 251);
    static readonly Color Muted = Color.FromArgb(170, 193, 217);
    readonly ComboBox sources = new ComboBox();
    readonly Label clock = new BufferedClockLabel();
    readonly Label status = new Label();
    readonly Label detail = new Label();
    readonly Button sync = new Button();
    readonly Button floatButton = new Button();
    readonly Timer timer = new Timer { Interval = 15 };
    readonly Timer refresh = new Timer { Interval = 120000 };
    Program.Sample calibration;
    Form overlay;
    Label overlayClock;
    Size overlaySize = new Size(188, 32);
    int requestId;
    DateTimeOffset syncedAt;

    public ClockForm()
    {
        Text = "平台时钟";
        Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        ClientSize = new Size(558, 320);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = Background;
        ForeColor = TextColor;
        Font = new Font("Microsoft YaHei UI", 10);
        AddLabel(this, new Label(), "平台时钟", 24, 16, 510, 32, 16, TextColor);
        AddLabel(this, new Label(), "北京时间  ·  UTC+8", 26, 52, 500, 25, 10, Muted);
        AddLabel(this, clock, "", 24, 83, 510, 86, 39, TextColor);
        clock.Font = new Font("Consolas", 39);
        clock.BackColor = PanelColor;
        clock.TextAlign = ContentAlignment.MiddleCenter;
        AddLabel(this, new Label(), "时间源", 24, 190, 63, 32, 10, Muted);
        sources.SetBounds(90, 191, 134, 30);
        sources.DropDownStyle = ComboBoxStyle.DropDownList;
        sources.Items.AddRange(Program.Names);
        Controls.Add(sources);
        SetupButton(sync, "立即同步", 238, 189, 132);
        SetupButton(floatButton, "开启悬浮窗", 384, 189, 150);
        AddLabel(this, status, "", 26, 237, 508, 26, 10, TextColor);
        AddLabel(this, detail, "", 26, 266, 508, 39, 9, Muted);
        using (var key = Registry.CurrentUser.OpenSubKey(@"Software\PlatformClock"))
        {
            int saved = key == null ? 0 : (int)key.GetValue("Source", 0);
            sources.SelectedIndex = Math.Max(0, Math.Min(saved, Program.Names.Length - 1));
        }
        sources.SelectedIndexChanged += async delegate {
            using (var key = Registry.CurrentUser.CreateSubKey(@"Software\PlatformClock"))
                key.SetValue("Source", sources.SelectedIndex);
            await Synchronize(true);
        };
        sync.Click += async delegate { await Synchronize(false); };
        floatButton.Click += delegate { ToggleOverlay(); };
        timer.Tick += delegate { RenderClock(); };
        refresh.Tick += async delegate { if (sync.Enabled && sources.SelectedIndex > 0) await Synchronize(false); };
        Shown += async delegate { timer.Start(); refresh.Start(); RenderClock(); await Synchronize(true); };
        FormClosed += delegate {
            if (overlay != null) overlay.Close();
            timer.Dispose();
            refresh.Dispose();
        };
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

    async Task Synchronize(bool reset)
    {
        int current = ++requestId;
        int source = sources.SelectedIndex;
        if (reset) calibration = null;
        if (source == 0)
        {
            sync.Enabled = false;
            status.Text = "正在显示 Windows 系统时钟";
            detail.Text = "显示毫秒，实际精度取决于系统校时和屏幕刷新率。";
            return;
        }
        sync.Enabled = false;
        status.Text = calibration == null ? "校准中 · 暂用系统时间" : "正在重新校准";
        detail.Text = new Uri(Program.Urls[source]).Host;
        try
        {
            var sample = await Program.Sync(source);
            if (IsDisposed || current != requestId) return;
            calibration = sample;
            syncedAt = DateTimeOffset.Now;
            status.Text = string.Format("已同步 {0}  ·  往返 {1:F0} ms  ·  采样估计 ±{2:F0} ms",
                Program.Names[source], sample.Rtt, Math.Ceiling(sample.Uncertainty));
            detail.Text = string.Format("{0}  ·  {1:HH:mm:ss} 校准  ·  每 2 分钟重试同步",
                source == 1 ? "毫秒时间戳接口" : "HTTP Date 秒级时间信号", syncedAt);
        }
        catch (Exception ex)
        {
            if (IsDisposed || current != requestId) return;
            status.Text = calibration == null ? "校准失败 · 显示系统时间" :
                string.Format("重新校准失败 · 沿用 {0:HH:mm:ss} 的校准结果", syncedAt);
            detail.Text = ex.Message;
        }
        finally { if (!IsDisposed && current == requestId) sync.Enabled = true; }
    }

    void RenderClock()
    {
        var now = calibration == null ? DateTimeOffset.UtcNow : calibration.Now;
        string value = now.ToOffset(TimeSpan.FromHours(8)).ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
        clock.Text = value;
        if (overlayClock != null)
            overlayClock.Text = value + (calibration == null && sources.SelectedIndex > 0 ? "  本机" : "");
    }

    void ToggleOverlay()
    {
        if (overlay != null) { overlay.Close(); return; }
        overlay = new Form {
            Text = "平台时钟 · 悬浮窗", ClientSize = overlaySize, TopMost = true, ShowInTaskbar = false,
            FormBorderStyle = FormBorderStyle.None, BackColor = PanelColor, StartPosition = FormStartPosition.Manual,
            MinimumSize = new Size(170, 32)
        };
        var area = Screen.FromControl(this).WorkingArea;
        overlay.Location = new Point(area.Right - overlay.Width - 24, area.Top + 28);
        overlayClock = new BufferedClockLabel { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter,
            BackColor = PanelColor, ForeColor = TextColor, Font = new Font("Consolas", 15) };
        var close = new Button { Text = "×", Width = 26, Dock = DockStyle.Right,
            FlatStyle = FlatStyle.Flat, BackColor = PanelColor, ForeColor = TextColor };
        close.FlatAppearance.BorderSize = 0;
        close.Padding = new Padding(0, 0, 0, 10);
        close.Click += delegate { overlay.Close(); };
        Point origin = Point.Empty;
        overlayClock.MouseDown += delegate(object sender, MouseEventArgs e) {
            if (e.Button == MouseButtons.Left) origin = new Point(Cursor.Position.X - overlay.Left, Cursor.Position.Y - overlay.Top);
        };
        overlayClock.MouseMove += delegate(object sender, MouseEventArgs e) {
            if (e.Button == MouseButtons.Left) overlay.Location = new Point(Cursor.Position.X - origin.X, Cursor.Position.Y - origin.Y);
        };
        overlay.Controls.Add(overlayClock);
        overlay.Controls.Add(close);
        var grip = new Panel {
            Size = new Size(13, 13), Location = new Point(overlay.ClientSize.Width - 13, overlay.ClientSize.Height - 13),
            Anchor = AnchorStyles.Bottom | AnchorStyles.Right, Cursor = Cursors.SizeNWSE, BackColor = PanelColor
        };
        grip.Paint += delegate(object sender, PaintEventArgs e) {
            using (var pen = new Pen(Muted))
            {
                e.Graphics.DrawLine(pen, 3, 10, 10, 3);
                e.Graphics.DrawLine(pen, 7, 10, 10, 7);
            }
        };
        Point resizeStart = Point.Empty;
        Size startSize = Size.Empty;
        grip.MouseDown += delegate(object sender, MouseEventArgs e) {
            if (e.Button != MouseButtons.Left) return;
            resizeStart = Cursor.Position;
            startSize = overlay.ClientSize;
            grip.Capture = true;
        };
        grip.MouseMove += delegate {
            if (!grip.Capture || MouseButtons != MouseButtons.Left) return;
            Point pointer = Cursor.Position;
            overlay.ClientSize = new Size(Math.Max(170, startSize.Width + pointer.X - resizeStart.X),
                Math.Max(32, startSize.Height + pointer.Y - resizeStart.Y));
        };
        grip.MouseUp += delegate { grip.Capture = false; };
        overlay.Controls.Add(grip);
        grip.BringToFront();
        Font scaledFont = overlayClock.Font;
        EventHandler scaleClock = delegate {
            overlaySize = overlay.ClientSize;
            float points = Math.Max(10, Math.Min((overlaySize.Width - 26) * 0.075f, overlaySize.Height * 0.42f));
            points = (float)Math.Round(points * 2) / 2;
            if (scaledFont.Size == points) return;
            var previous = scaledFont;
            scaledFont = new Font("Consolas", points);
            overlayClock.Font = scaledFont;
            previous.Dispose();
        };
        overlay.ClientSizeChanged += scaleClock;
        scaleClock(overlay, EventArgs.Empty);
        overlay.Disposed += delegate { scaledFont.Dispose(); };
        overlay.FormClosed += delegate { overlay = null; overlayClock = null; floatButton.Text = "开启悬浮窗"; };
        floatButton.Text = "关闭悬浮窗";
        RenderClock();
        overlay.Show();
    }
}

