using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

static class PlatformClockTests
{
    static readonly DateTimeOffset Target = new DateTimeOffset(2026, 12, 10, 20, 0, 0, Countdown.BeijingOffset);

    [DllImport("user32.dll")]
    static extern IntPtr SendMessage(IntPtr window, int message, IntPtr parameter, IntPtr data);

    [DllImport("user32.dll")]
    static extern IntPtr GetLastActivePopup(IntPtr window);

    [DllImport("user32.dll")]
    static extern bool PostMessage(IntPtr window, int message, IntPtr parameter, IntPtr data);

    [DllImport("dwmapi.dll")]
    static extern int DwmFlush();

    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr window, int id);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32.dll")] static extern void mouse_event(uint flags, uint x, uint y, uint data, UIntPtr extraInfo);

    sealed class TestHotKey : Form
    {
        internal int Hits;

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == 0x0312 && message.WParam.ToInt32() == 1) Hits++;
            base.WndProc(ref message);
        }
    }

    [STAThread]
    static void Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--arrival-marker")
        {
            File.AppendAllText(args[1], "launched" + Environment.NewLine);
            return;
        }
        try
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            if (args.Length == 1 && args[0] == "--bark-only")
            {
                TestActivitySettingsAndBark();
                return;
            }
            if (args.Length == 1 && args[0] == "--time-grid-only")
            {
                TestTimeGrid();
                return;
            }
            TestTimeGrid();
            TestCountdown();
            TestSampleAndPlacement();
            TestWindows();
            TestArrivalActions();
            TestOffsetClick();
            TestActivitySettingsAndBark();
            TestScaledMainLayout();
            Console.WriteLine("Countdown, calibration, reminder and overlay tests passed.");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.GetBaseException().Message);
            Environment.ExitCode = 1;
        }
    }

    static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
    }

    static void TestTimeGrid()
    {
        string path = @"Software\PlatformClockTests-" + Guid.NewGuid().ToString("N");
        using (var form = new ClockForm(source => Task.FromResult(Sample(Target)), path) { TopMost = true })
        {
            form.Show();
            Application.DoEvents();
            foreach (string name in new[] { "hours", "minutes", "seconds" })
            {
                var part = Field<TimeGridComboBox>(form, name);
                int count = name == "hours" ? 24 : 60;
                part.SelectedIndex = 7;
                SendMessage(part.Handle, 0x0201, new IntPtr(1), IntPtr.Zero);
                var popup = CurrentTimeGrid(part);
                Check(popup != null && popup.Visible, "Mouse opens the time grid");
                var panel = (Panel)((ToolStripControlHost)popup.Items[0]).Control;
                var items = panel.Controls.OfType<Button>().ToArray();
                Check(items.Length == count && items[0].Text == "00" && items[count - 1].Text == (count - 1).ToString("00") &&
                    items.GroupBy(item => item.Top).Select(row => row.Count()).SequenceEqual(
                        Enumerable.Range(0, (count + 4) / 5).Select(row => Math.Min(5, count - row * 5))), "Grid keeps the full range in five columns");
                Check(items[7].BackColor == SystemColors.Highlight, "Grid highlights the saved value");
                Console.WriteLine("{0}: {1} options, {2} grid rows, popup {3}x{4}px", name, count,
                    (count + 4) / 5, popup.Width, popup.Height);
                if (name == "minutes") CaptureTimeGrid(popup);
                PressGridKey(items[7], Keys.Down);
                Check(items[12].Focused, "Down moves one row");
                PressGridKey(items[12], Keys.Right);
                Check(items[13].Focused, "Right moves one column");
                PressGridKey(items[13], Keys.Escape);
                Check(!popup.Visible && part.SelectedIndex == 7, "Escape dismisses without selecting");
                PressGridKey(part, Keys.F4);
                popup = CurrentTimeGrid(part);
                Check(popup != null && popup.Visible, "F4 opens the time grid");
                panel = (Panel)((ToolStripControlHost)popup.Items[0]).Control;
                items = panel.Controls.OfType<Button>().ToArray();
                PressGridKey(items[7], Keys.End);
                Check(items[count - 1].Focused, "End reaches the last grid option");
                PressGridKey(items[count - 1], Keys.Enter);
                Check(part.SelectedIndex == count - 1 && !popup.Visible, "Enter picks the last grid value");
                PressGridKey(part, Keys.Space);
                popup = CurrentTimeGrid(part);
                Check(popup != null && popup.Visible, "Space opens the time grid");
                panel = (Panel)((ToolStripControlHost)popup.Items[0]).Control;
                ((Button)panel.Controls[0]).PerformClick();
                Check(part.SelectedIndex == 0 && !popup.Visible, "Click picks the first grid value");
            }
            form.Close();
        }
    }

    static ToolStripDropDown CurrentTimeGrid(TimeGridComboBox part)
    {
        return (ToolStripDropDown)typeof(TimeGridComboBox).GetField("popup", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(part);
    }

    static void PressGridKey(Control control, Keys key)
    {
        Check(PostMessage(control.Handle, 0x0100, new IntPtr((int)key), IntPtr.Zero), "Post key to the grid's test window");
        Application.DoEvents();
    }

    static void CaptureTimeGrid(ToolStripDropDown popup)
    {
        string directory = Environment.GetEnvironmentVariable("PLATFORM_CLOCK_CAPTURE_DIR");
        if (string.IsNullOrEmpty(directory)) return;
        Directory.CreateDirectory(directory);
        popup.Refresh();
        DwmFlush();
        using (var bitmap = new Bitmap(popup.Width, popup.Height))
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.CopyFromScreen(popup.Location, Point.Empty, bitmap.Size);
            bitmap.Save(Path.Combine(directory, "minutes-grid.png"), ImageFormat.Png);
        }
    }

    static void TestCountdown()
    {
        DateTimeOffset shifted;
        string error;
        var midnightOffset = Countdown.BeijingTarget(new DateTime(2026, 12, 11), TimeSpan.Zero);
        Check(Countdown.TryOffset(midnightOffset, Countdown.OffsetMode.Earlier, "250", out shifted, out error) &&
            shifted == midnightOffset.AddMilliseconds(-250) && shifted.Day == 10, "Earlier offset crosses midnight at millisecond precision");
        Check(Countdown.TryOffset(shifted, Countdown.OffsetMode.Later, "500", out shifted, out error) &&
            shifted == midnightOffset.AddMilliseconds(250), "Later offset crosses midnight at millisecond precision");
        Check(Countdown.TryOffset(midnightOffset, Countdown.OffsetMode.None, "invalid", out shifted, out error) && shifted == midnightOffset,
            "No offset disregards the disabled text field");
        Check(!Countdown.TryOffset(midnightOffset, Countdown.OffsetMode.Later, "-1", out shifted, out error) &&
            !Countdown.TryOffset(midnightOffset, Countdown.OffsetMode.Later, "1.5", out shifted, out error) &&
            !Countdown.TryOffset(midnightOffset, Countdown.OffsetMode.Later, long.MaxValue.ToString(), out shifted, out error) &&
            !Countdown.TryOffset(midnightOffset, Countdown.OffsetMode.Later, "315537897599999", out shifted, out error),
            "Reject negative, fractional, arithmetic overflow, and date overflow offsets");
        var activity = new Countdown(1, Target, 30, Target.AddSeconds(-60));
        Check(activity.Update(Target.AddMilliseconds(-30001)) == Countdown.Result.None, "Early trigger before boundary");
        Check(activity.Update(Target.AddSeconds(-30)) == Countdown.Result.Early, "Early trigger at boundary");
        activity.Update(Target.AddSeconds(-35));
        Check(activity.Update(Target.AddSeconds(-29)) == Countdown.Result.None, "Repeated early trigger after rollback");
        Check(activity.Display(Target.AddTicks(-1)) == "00:00:01", "Final fractional second rounds up");
        Check(activity.Update(Target) == Countdown.Result.Due, "Due trigger at boundary");
        activity.Update(Target.AddSeconds(-2));
        Check(activity.Update(Target.AddSeconds(1)) == Countdown.Result.None && activity.Display(Target) == "已到点", "Due state survives rollback");

        activity = new Countdown(0, Target, 30, Target.AddSeconds(-15));
        Check(activity.Update(Target.AddSeconds(-14)) == Countdown.Result.None, "Skip early reminder when starting inside its window");
        Check(activity.Update(Target) == Countdown.Result.Due, "Late start still triggers due reminder");
        activity = new Countdown(0, Target, 0, Target.AddSeconds(-40));
        Check(activity.Update(Target.AddSeconds(-1)) == Countdown.Result.None, "Early reminder disabled");
        activity = new Countdown(1, Target, 30, Target.AddSeconds(-31));
        Check(activity.Update(Target.AddSeconds(1)) == Countdown.Result.Due, "Jump across both thresholds triggers only due");

        foreach (int delay in new[] { 20, 60, 61 })
        {
            activity = new Countdown(1, Target, 30, Target.AddMinutes(-1));
            Check(activity.Update(null) == Countdown.Result.None && activity.Display(null) == "--:--:--", "Missing calibration pauses activity");
            var result = activity.Update(Target.AddSeconds(delay));
            Check(result == (delay <= 60 ? Countdown.Result.RecoveredDue : Countdown.Result.None), "Recovered reminder grace period");
            Check(activity.State == (delay <= 60 ? Countdown.Phase.Due : Countdown.Phase.Missed), "Recovered activity outcome");
            Check(activity.Update(Target.AddMinutes(2)) == Countdown.Result.None, "No repeat after recovery");
        }

        var midnight = Countdown.BeijingTarget(new DateTime(2026, 12, 11, 0, 0, 0, DateTimeKind.Local), TimeSpan.Zero);
        Check(midnight.UtcDateTime == new DateTime(2026, 12, 10, 16, 0, 0, DateTimeKind.Utc), "Beijing date ignores OS time zone and DateTime kind");
        activity = new Countdown(0, midnight.AddSeconds(10), 0, midnight.AddSeconds(-10));
        Check(activity.Display(midnight.AddSeconds(-10)) == "00:00:20" && activity.Display(midnight) == "00:00:10", "Continuous across Beijing midnight");
        Check(activity.Display(midnight.AddDays(-1)) == "1 天 00:00:10", "Display full days");
        try { new Countdown(0, Target, 30, Target); }
        catch (ArgumentOutOfRangeException) { return; }
        throw new InvalidOperationException("Accepted a target at the current time");
    }

    static void TestSampleAndPlacement()
    {
        var sample = new Program.Sample { Time = Target, Tick = 100 };
        long expiry = sample.Tick + 300L * Stopwatch.Frequency;
        Check(sample.IsFresh(expiry - 1) && !sample.IsFresh(expiry), "Sample expires at five minutes");
        Check(sample.At(sample.Tick + Stopwatch.Frequency) == Target.AddSeconds(1), "Sample uses monotonic elapsed time");
        var primary = new Rectangle(0, 0, 1920, 1040);
        var secondary = new Rectangle(-1280, 0, 1280, 760);
        var original = new Rectangle(-500, 510, 300, 70);
        var minimum = new Size(188, 58);
        Check(ClockForm.FitOverlay(original, minimum, new[] { primary, secondary }, primary) == original, "Restore negative display coordinates");
        var moved = ClockForm.FitOverlay(original, minimum, new[] { primary }, primary);
        Check(primary.Contains(moved) && moved.Size == original.Size, "Recover after secondary display removal");
        var smaller = new Rectangle(0, 0, 640, 480);
        Check(smaller.Contains(ClockForm.FitOverlay(new Rectangle(610, 430, 820, 520), minimum, new[] { smaller }, smaller)), "Clamp after resolution or scaling change");
    }

    static T Field<T>(ClockForm form, string name)
    {
        return (T)typeof(ClockForm).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(form);
    }

    static void Tick(ClockForm form)
    {
        typeof(ClockForm).GetMethod("RenderClock", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(form, null);
    }

    static Program.Sample Sample(DateTimeOffset time, int age = 0)
    {
        return new Program.Sample {
            Time = time.AddSeconds(-age), Tick = Stopwatch.GetTimestamp() - age * (long)Stopwatch.Frequency,
            Rtt = 30, Uncertainty = 16
        };
    }

    static void AnswerConfirmation(ClockForm form, bool yes, Action open)
    {
        bool answered = false;
        using (var timer = new System.Windows.Forms.Timer { Interval = 50 })
        {
            timer.Tick += delegate {
                IntPtr popup = GetLastActivePopup(form.Handle);
                if (popup == form.Handle || popup == IntPtr.Zero) return;
                timer.Stop();
                answered = PostMessage(popup, 0x0111, new IntPtr(yes ? 6 : 7), IntPtr.Zero);
            };
            timer.Start();
            open();
        }
        Check(answered, "Expected a confirmation dialog");
    }

    static void ResizeWithGrip(Form overlay, Size delta)
    {
        var grip = overlay.Controls.OfType<Panel>().Single();
        var original = Cursor.Position;
        try
        {
            var location = grip.PointToScreen(new Point(grip.Width / 2, grip.Height / 2));
            Cursor.Position = location;
            var args = new MouseEventArgs(MouseButtons.Left, 1, grip.Width / 2, grip.Height / 2, 0);
            foreach (string method in new[] { "OnMouseDown", "OnMouseMove", "OnMouseUp" })
            {
                if (method == "OnMouseMove") Cursor.Position = location + delta;
                typeof(Control).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic).Invoke(grip, new object[] { args });
            }
        }
        finally { Cursor.Position = original; }
    }

    static void CheckTextFits(Label label)
    {
        using (var graphics = label.CreateGraphics())
        {
            var text = TextRenderer.MeasureText(graphics, label.Text, label.Font, Size.Empty,
                TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            Check(label.ClientSize.Width >= text.Width && label.ClientSize.Height >= text.Height, "Overlay text fits: " + label.Text);
        }
    }

    static void CaptureOverlay(Form overlay, string name, params Label[] centeredClocks)
    {
        string directory = Environment.GetEnvironmentVariable("PLATFORM_CLOCK_CAPTURE_DIR");
        if (string.IsNullOrEmpty(directory)) return;
        Directory.CreateDirectory(directory);
        overlay.Refresh();
        DwmFlush();
        using (var bitmap = new Bitmap(overlay.ClientSize.Width, overlay.ClientSize.Height))
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.CopyFromScreen(overlay.PointToScreen(Point.Empty), Point.Empty, bitmap.Size);
            bitmap.Save(Path.Combine(directory, name + ".png"), ImageFormat.Png);
            foreach (var label in centeredClocks) CheckClockPixels(bitmap, label.Bounds);
        }
    }

    static void CheckClockPixels(Bitmap bitmap, Rectangle area)
    {
        int left = area.Right, right = area.Left, top = area.Bottom, bottom = area.Top;
        for (int y = area.Top; y < area.Bottom; y++)
        {
            for (int x = area.Left; x < area.Right; x++)
            {
                var pixel = bitmap.GetPixel(x, y);
                if (Math.Max(pixel.R, Math.Max(pixel.G, pixel.B)) < 160) continue;
                left = Math.Min(left, x);
                right = Math.Max(right, x);
                top = Math.Min(top, y);
                bottom = Math.Max(bottom, y);
            }
        }
        Check(right > left && bottom > top && Math.Abs(left + right + 1 - area.Left - area.Right) <= 6 &&
            Math.Abs(top + bottom + 1 - area.Top - area.Bottom) <= 6, "Clock glyphs centered in desktop pixels");
    }

    static void TestWindows()
    {
        string path = @"Software\PlatformClockTests-" + Guid.NewGuid().ToString("N");
        var requests = new List<TaskCompletionSource<Program.Sample>>();
        Func<int, Task<Program.Sample>> sync = delegate {
            var request = new TaskCompletionSource<Program.Sample>();
            requests.Add(request);
            return request.Task;
        };
        try
        {
            Rectangle saved;
            float scale;
            using (var form = new ClockForm(sync, path))
            {
                form.Show();
                Application.DoEvents();
                var sources = Field<ComboBox>(form, "sources");
                var status = Field<Label>(form, "status");
                var start = Field<Button>(form, "start");
                var cancel = Field<Button>(form, "cancel");
                var floating = Field<Button>(form, "floatButton");
                var message = Field<Label>(form, "activityMessage");
                var normalColor = message.ForeColor;
                sources.SelectedIndex = 2;
                start.PerformClick();
                Check(Field<Countdown>(form, "activity") == null, "Network start rejected before first calibration");
                var errorColor = message.ForeColor;
                Check(errorColor.R > errorColor.G && errorColor.R > errorColor.B && errorColor != normalColor, "Uncalibrated validation is red");
                sources.SelectedIndex = 1;
                var current = Sample(Target.AddMinutes(-2));
                requests[1].SetResult(current);
                Application.DoEvents();
                requests[0].SetResult(Sample(Target.AddHours(4)));
                Application.DoEvents();
                Check(Field<Program.Sample>(form, "calibration") == current && status.Text.Contains("淘宝 · 已校准"), "Late request cannot replace current source");
                Check(Field<Label>(form, "detail").Text.Contains("毫秒级时间戳"), "Taobao precision label");
                SetActivityTime(form, Target.DateTime);
                floating.PerformClick();
                var overlay = Field<Form>(form, "overlay");
                var overlayStatus = Field<Label>(form, "overlayStatus");
                var overlayClock = Field<Label>(form, "overlayClock");
                var overlayCountdown = Field<Label>(form, "overlayCountdown");
                var clock = Field<Label>(form, "clock");
                Check(!overlayStatus.Visible && !overlayCountdown.Visible && overlayClock.Text == clock.Text, "Idle overlay shows only the clock");
                using (var graphics = overlay.CreateGraphics()) scale = graphics.DpiX / 96f;
                Check(overlay.ClientSize == new Size((int)(188 * scale), (int)(32 * scale)), "Compact initial size");
                overlayClock.Text = "16:38:12.141";
                CaptureOverlay(overlay, "default-clock", overlayClock);
                ResizeWithGrip(overlay, new Size(-32, -16));
                var compact = overlay.ClientSize;
                Check(compact == new Size((int)(170 * scale), (int)(32 * scale)), "Grip reaches compact minimum");
                var closeOverlay = overlay.Controls.OfType<Button>().Single();
                var grip = overlay.Controls.OfType<Panel>().Single();
                Check(overlayClock.Bounds == new Rectangle(0, 0, closeOverlay.Left, compact.Height) &&
                    overlayClock.Font.Name == "Consolas" && !closeOverlay.Bounds.IntersectsWith(grip.Bounds),
                    "Clock fills its content area in Consolas and close zone is clear of the grip");
                overlayClock.Text = "16:38:12.141";
                CaptureOverlay(overlay, "minimum-clock", overlayClock);
                start.PerformClick();
                Check(Field<Countdown>(form, "activity").Source == 1, "Activity binds calibrated source");
                Check(message.ForeColor == normalColor && message.Text == "", "Successful start resets validation color");
                var active = overlay.ClientSize;
                Check(active.Width == compact.Width && active.Height == compact.Height + (int)(26 * scale) &&
                    overlayClock.Text == clock.Text && overlayCountdown.Visible && overlayCountdown.Text.StartsWith("剩余 ") &&
                    !overlayStatus.Visible && overlayClock.Bottom == overlayCountdown.Top && overlayCountdown.Right == closeOverlay.Left &&
                    !overlayCountdown.Bounds.IntersectsWith(grip.Bounds), "Min-width activity shows separate centered clock and countdown rows");
                CaptureOverlay(overlay, "minimum-countdown", overlayClock, overlayCountdown);
                CheckTextFits(overlayClock);
                CheckTextFits(overlayCountdown);
                cancel.PerformClick();
                Check(overlay.ClientSize == compact && !overlayCountdown.Visible, "Cancel restores compact clock");
                start.PerformClick();
                Console.WriteLine("Overlay at {0:P0} scale: initial {1}x{2}, minimum {3}x{4} pixels.", scale,
                    (int)(188 * scale), (int)(32 * scale), compact.Width, compact.Height);
                Field<Button>(form, "sync").PerformClick();
                requests[2].SetException(new InvalidOperationException("Simulated failure"));
                Application.DoEvents();
                Check(status.Text.Contains("旧校准") && overlayStatus.Visible && overlayStatus.Text == "旧校准", "Fresh failed sample shared by both windows");
                Check(overlay.ClientSize.Height == active.Height + (int)(22 * scale) && overlayCountdown.Visible &&
                    overlayCountdown.Bottom == overlayStatus.Top, "Warning adds a row below both clock and countdown");
                CheckTextFits(overlayStatus);
                CaptureOverlay(overlay, "stale-calibration", overlayClock, overlayCountdown);
                current.Tick -= 300L * Stopwatch.Frequency;
                Tick(form);
                Check(Field<Countdown>(form, "activity").State == Countdown.Phase.Waiting && overlayClock.Text == clock.Text &&
                    overlayCountdown.Text == "剩余 --:--:--" && overlayStatus.Visible && overlayStatus.Text.Contains("本机") &&
                    overlayStatus.Text.Contains("暂停"), "Expired sample pauses countdown and keeps current local Beijing time visible");
                CheckTextFits(overlayStatus);
                CaptureOverlay(overlay, "paused-calibration", overlayClock, overlayCountdown);
                form.WindowState = FormWindowState.Minimized;
                Check(overlay.Visible && overlay.TopMost, "Overlay stays visible while main window is minimized");
                SendMessage(form.Handle, 0x0218, new IntPtr(4), IntPtr.Zero);
                SendMessage(form.Handle, 0x0218, new IntPtr(0x12), IntPtr.Zero);
                Application.DoEvents();
                Check(requests.Count == 4, "Resume starts immediate calibration");
                requests[3].SetResult(Sample(Target.AddSeconds(20)));
                Application.DoEvents();
                var reminder = Field<Form>(form, "reminder");
                Check(reminder != null && reminder.Visible && (GetWindowLong(reminder.Handle, -20) & 8) != 0 &&
                    reminder.Text.Contains("校准恢复后提醒"), "Recovery reminder stays topmost while minimized");
                Check(overlayClock.Text == clock.Text && !overlayStatus.Visible && Field<Label>(form, "activityStatus").Text == "已到点", "Recovered due restores floating clock and keeps main result");
                Check(overlay.ClientSize == compact && !overlayCountdown.Visible, "Due restores compact preference and hides countdown");
                CheckTextFits(overlayClock);
                CaptureOverlay(overlay, "restored-clock", overlayClock);
                Check(closeOverlay.Visible && closeOverlay.ClientSize.Height - closeOverlay.Padding.Bottom >= 16 &&
                    overlay.ClientRectangle.Contains(grip.Bounds), "Close button and resize grip both fit at minimum");
                Tick(form);
                Check(Field<Form>(form, "reminder") == reminder, "Recovery reminder stays singular");
                form.WindowState = FormWindowState.Normal;
                cancel.PerformClick();
                Check(Field<Countdown>(form, "activity") == null && Field<Form>(form, "reminder") == null, "Cancel clears activity and popup");
                start.PerformClick();
                Check(message.Text.Contains("必须晚于") && message.ForeColor == errorColor, "Past target rejected in red");
                SetActivityTime(form, Target.AddMinutes(2).DateTime);
                start.PerformClick();
                var restarted = Field<Countdown>(form, "activity");
                Check(restarted.Target == Target.AddMinutes(2) && message.ForeColor == normalColor, "Restart uses edited target and resets message color");
                AnswerConfirmation(form, false, delegate { sources.SelectedIndex = 3; });
                Check(sources.SelectedIndex == 1 && Field<Countdown>(form, "activity") == restarted, "Declining source switch retains activity");
                AnswerConfirmation(form, false, form.Close);
                Check(form.Visible && Field<Countdown>(form, "activity") == restarted, "Declining exit retains activity");
                Field<Button>(form, "sync").PerformClick();
                var oldRequest = requests[requests.Count - 1];
                AnswerConfirmation(form, true, delegate { sources.SelectedIndex = 3; });
                Check(Field<Countdown>(form, "activity") == null && Field<ComboBox>(form, "hours").SelectedIndex == Target.Hour &&
                    Field<ComboBox>(form, "minutes").SelectedIndex == 2, "Confirming switch clears activity and retains input");
                requests[requests.Count - 1].SetResult(Sample(Target));
                oldRequest.SetResult(Sample(Target.AddMinutes(3)));
                Application.DoEvents();
                Check(status.Text.Contains("茅台官网 · 已校准") && Field<Label>(form, "detail").Text.Contains("秒级 HTTP Date") &&
                    Field<Form>(form, "reminder") == null, "Late request after cancellation does not send reminder");
                Check(!overlayStatus.Visible && overlayClock.Text == clock.Text, "Idle floating clock has no source/status line");
                start.PerformClick();
                Field<Program.Sample>(form, "calibration").Time = Target.AddMinutes(2);
                Tick(form);
                var due = Field<Form>(form, "reminder");
                Check(due != null && due.Text == "活动已到点" && overlayClock.Text == clock.Text && !overlayStatus.Visible,
                    "Normal due sends a reminder and immediately restores floating clock");
                CaptureOverlay(overlay, "clock-after-target", overlayClock);
                Tick(form);
                Check(Field<Form>(form, "reminder") == due && message.ForeColor == normalColor, "Normal due reminder triggers once and uses normal color");
                // Use the actual close control at the compact size, then resize and persist a larger preference.
                closeOverlay.PerformClick();
                Check(Field<Form>(form, "overlay") == null, "Close button works at minimum size");
                floating.PerformClick();
                overlay = Field<Form>(form, "overlay");
                ResizeWithGrip(overlay, new Size(-1, 55));
                Check(overlay.Height > compact.Height, "User can enlarge the overlay with the grip");
                saved = overlay.Bounds;
                SetActivityTime(form, Target.AddMinutes(4).DateTime);
                start.PerformClick();
                floating.PerformClick();
                AnswerConfirmation(form, true, form.Close);
            }
            using (var reopened = new ClockForm(sync, path))
            {
                reopened.Show();
                Application.DoEvents();
                Check(Field<Countdown>(reopened, "activity") == null, "Activity is not persisted");
                Field<Button>(reopened, "floatButton").PerformClick();
                Check(Field<Form>(reopened, "overlay").Bounds == saved, "Overlay position and size persist after reopening app form");
                reopened.Close();
            }
            using (var key = Registry.CurrentUser.CreateSubKey(path))
            {
                key.DeleteValue("OverlayLayout");
                key.SetValue("OverlayHeight", (int)(58 * scale));
            }
            using (var migrated = new ClockForm(sync, path))
            {
                migrated.Show();
                Application.DoEvents();
                Field<Button>(migrated, "floatButton").PerformClick();
                var bounds = Field<Form>(migrated, "overlay").Bounds;
                Check(bounds.Location == saved.Location && bounds.Width == saved.Width && bounds.Height == (int)(32 * scale),
                    "Legacy minimum height compacts while position and width are retained");
                migrated.Close();
            }
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(path, false); }
    }

    static void PumpUntil(Func<bool> complete, int timeout)
    {
        var watch = Stopwatch.StartNew();
        while (!complete() && watch.ElapsedMilliseconds < timeout)
        {
            Application.DoEvents();
            Thread.Sleep(10);
        }
    }

    static void TestArrivalActions()
    {
        string id = Guid.NewGuid().ToString("N");
        string path = @"Software\PlatformClockTests-" + id;
        string marker = Path.Combine(Path.GetTempPath(), "Platform Clock test " + id + ".txt");
        var sample = Sample(Target.AddMinutes(-2));
        using (var key = Registry.CurrentUser.CreateSubKey(path)) key.SetValue("Source", 1);
        try
        {
            using (var listener = new TestHotKey { Text = "平台时钟测试监听器",
                StartPosition = FormStartPosition.Manual, Bounds = new Rectangle(30, 30, 250, 90), TopMost = true })
            using (var form = new ClockForm(source => Task.FromResult(sample), path) { TopMost = true })
            {
                IntPtr handle = listener.Handle;
                // Register an uncommon key combination before injecting it. Never issue an unregistered test key.
                Check(RegisterHotKey(handle, 1, 0x4000 | 2 | 4, (uint)Keys.F24), "Register isolated Ctrl+Shift+F24 listener");
                try { TestArrivalUi(form, listener, sample, marker); }
                finally { UnregisterHotKey(handle, 1); }
            }
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(path, false);
            File.Delete(marker);
        }
    }

    static void TestArrivalUi(ClockForm form, TestHotKey listener, Program.Sample sample, string marker)
    {
        form.Show();
        Application.DoEvents();
        SetActivityTime(form, Target.DateTime);
        var mode = Field<ComboBox>(form, "actionMode");
        var start = Field<Button>(form, "start");
        var status = Field<Label>(form, "actionStatus");
        var program = Field<TextBox>(form, "programPath");
        var shortcut = Field<TextBox>(form, "shortcutInput");
        var test = Field<Button>(form, "testShortcut");
        var activate = Field<CheckBox>(form, "activateWindow");
        var windows = Field<ComboBox>(form, "targetWindow");
        Check(mode.SelectedIndex == 0, "Arrival default is reminder only");
        CheckActionButtons(form, mode);
        CaptureOverlay(form, "arrival-reminder-mode");
        mode.SelectedIndex = 1;
        CheckActionButtons(form, Field<Panel>(form, "programOptions"));
        start.PerformClick();
        Check(Field<Countdown>(form, "activity") == null && Field<Label>(form, "activityMessage").Text.Contains(".exe"), "Invalid program rejected");
        program.Text = Application.ExecutablePath;
        Field<TextBox>(form, "programArguments").Text = "--arrival-marker \"" + marker + "\"";
        start.PerformClick();
        CaptureOverlay(form, "arrival-program-mode");
        program.Text = @"C:\invalid-after-start.exe";
        SetSampleTime(sample, Target.AddSeconds(-29));
        Tick(form);
        var earlyReminder = Field<Form>(form, "reminder");
        Check(earlyReminder != null && earlyReminder.Text == "活动即将开始" && !File.Exists(marker), "Early reminder does not run the action");
        PumpUntil(() => false, 650);
        Check(earlyReminder.Visible, "Early reminder stays visible before timeout");
        SetSampleTime(sample, Target);
        var dueAge = Stopwatch.StartNew();
        Tick(form);
        var due = Field<Form>(form, "reminder");
        Check(earlyReminder.IsDisposed && due != null && due.Text == "活动已到点", "Due reminder replaces early window");
        PumpUntil(() => File.Exists(marker), 3000);
        Check(status.Text.StartsWith("已启动程序") && File.Exists(marker), "Configured local EXE launches with quoted arguments");
        CaptureOverlay(due, "arrival-due-reminder");
        SetSampleTime(sample, Target.AddSeconds(-1));
        Tick(form);
        SetSampleTime(sample, Target.AddSeconds(1));
        Tick(form);
        PumpUntil(() => dueAge.ElapsedMilliseconds >= 9600, 9900);
        Check(due.Visible, "Due reminder starts a fresh ten-second timer");
        PumpUntil(() => due.IsDisposed, 1500);
        Check(due.IsDisposed && File.ReadAllLines(marker).Length == 1, "Reminder auto-closes and program runs only once");

        mode.SelectedIndex = 2;
        CheckActionButtons(form, Field<Panel>(form, "keyOptions"));
        Check(!activate.Checked && !windows.Enabled && Field<NumericUpDown>(form, "focusLead").Value == 1,
            "Key default does not activate a window and optional lead defaults to one second");
        Check(DesktopKeys.Parse("F7") != null && DesktopKeys.Parse("Ctrl+F7") != null && DesktopKeys.Parse("A,B") == null,
            "Parse single key and modifiers without sending real F7");
        shortcut.Text = "Invalid";
        test.PerformClick();
        Check(listener.Hits == 0 && Field<Label>(form, "activityMessage").Text.Contains("组合键"), "Invalid test shortcut is rejected");
        shortcut.Text = "Ctrl+Shift+F24";
        test.PerformClick();
        PumpUntil(() => listener.Hits == 1, 1500);
        Check(listener.Hits == 1 && status.Text.StartsWith("试发 · 已发送"), "Trial sends one key combination to isolated global listener");
        CaptureOverlay(form, "arrival-key-mode");
        SetSampleTime(sample, Target.AddMinutes(-2));
        start.PerformClick();
        Check(Field<ArrivalAction>(form, "arrivalAction").Window == null, "Direct action has no target window");
        MakeTestWindowForeground(form);
        SetSampleTime(sample, Target);
        Tick(form);
        PumpUntil(() => listener.Hits == 2, 1500);
        Check(listener.Hits == 2 && status.Text.StartsWith("已发送") && GetForegroundWindow() == form.Handle,
            string.Format("Direct due (hits={0}, status={1}, foreground={2}, main={3}, reminder={4})", listener.Hits, status.Text,
                GetForegroundWindow(), form.Handle, Field<Form>(form, "reminder").Handle));
        var manual = Field<Form>(form, "reminder");
        manual.Close();
        Tick(form);
        Check(manual.IsDisposed && Field<Form>(form, "reminder") == null && listener.Hits == 2, "Reminder closes manually and key does not repeat");

        SetSampleTime(sample, Target.AddMinutes(-2));
        start.PerformClick();
        Field<Countdown>(form, "activity").Update(null);
        SetSampleTime(sample, Target.AddSeconds(20));
        Tick(form);
        Check(listener.Hits == 2 && status.Text.StartsWith("已跳过动作") && Field<Form>(form, "reminder").Text.Contains("恢复"),
            "Calibration recovery shows reminder but skips action");

        listener.Show();
        Application.DoEvents();
        activate.Checked = true;
        var target = new DesktopKeys.TargetWindow(listener.Handle, (uint)Process.GetCurrentProcess().Id, listener.Text);
        var duplicate = new DesktopKeys.TargetWindow(form.Handle, target.ProcessId, listener.Text);
        string executable = target.ProcessName();
        Check(DesktopKeys.MatchSavedWindow(new[] { target }, listener.Text, executable) == target &&
            DesktopKeys.MatchSavedWindow(new[] { target, duplicate }, listener.Text, executable) == null &&
            DesktopKeys.MatchSavedWindow(new[] { target }, "Missing title", executable) == null,
            "Restore unique executable and title, but skip missing and ambiguous targets");
        windows.Items.Add(target);
        windows.SelectedItem = target;
        var offsetMode = Field<ComboBox>(form, "offsetMode");
        offsetMode.SelectedIndex = 2;
        Field<TextBox>(form, "offsetMilliseconds").Text = "250";
        var adjusted = Target.AddMilliseconds(250);
        SetSampleTime(sample, Target.AddMinutes(-2));
        start.PerformClick();
        CaptureOverlay(form, "arrival-target-mode");
        Check(Field<ArrivalAction>(form, "arrivalAction").Window == target && target.IsOpen && listener.Visible,
            "Test activity captured the visible target window");
        MakeTestWindowForeground(form);
        SetSampleTime(sample, Target.AddMilliseconds(-900));
        Tick(form);
        Check(!target.IsForeground, "Unadjusted lead boundary does not activate the target");
        SetSampleTime(sample, adjusted.AddMilliseconds(-900));
        Tick(form);
        PumpUntil(() => target.IsForeground, 250);
        Check(target.IsForeground && listener.Hits == 2, "Window is activated in the lead interval without sending a key");
        MakeTestWindowForeground(form);
        Check(!target.IsForeground, "Test simulates foreground being stolen before due");
        SetSampleTime(sample, adjusted);
        Tick(form);
        PumpUntil(() => listener.Hits == 3, 1500);
        Check(target.IsForeground && listener.Hits == 3, "Due reactivates target before sending one key combination");

        MakeTestWindowForeground(form);
        offsetMode.SelectedIndex = 0;
        SetSampleTime(sample, Target.AddMinutes(-2));
        start.PerformClick();
        listener.Hide();
        SetSampleTime(sample, Target);
        Tick(form);
        PumpUntil(() => status.Text.Contains("无法确认"), 500);
        Check(status.Text.Contains("无法确认") && listener.Hits == 3, "Unavailable foreground target is skipped");
        SetSampleTime(sample, Target.AddMinutes(-2));
        start.PerformClick();
        listener.Close();
        SetSampleTime(sample, Target);
        Tick(form);
        Check(status.Text.Contains("已关闭") && listener.Hits == 3, "Closed window is skipped without sending a key");
        form.Close();
        Console.WriteLine("Arrival program, isolated global and targeted hotkeys, recovery skip, and reminder dismissal tests passed.");
    }

    static void SetSampleTime(Program.Sample sample, DateTimeOffset time)
    {
        sample.Tick = Stopwatch.GetTimestamp();
        sample.Time = time;
    }

    static void SetActivityTime(ClockForm form, DateTime value)
    {
        Field<ComboBox>(form, "dateMode").SelectedIndex = 1;
        Field<DateTimePicker>(form, "activityDate").Value = value.Date;
        Field<ComboBox>(form, "hours").SelectedIndex = value.Hour;
        Field<ComboBox>(form, "minutes").SelectedIndex = value.Minute;
        Field<ComboBox>(form, "seconds").SelectedIndex = value.Second;
    }

    static void TestActivitySettingsAndBark()
    {
        const string fakeKey = "mock-device-key";
        const string fakeUrl = "https://bark.example.test/base/mock-device-key";
        const string officialUrl = "https://api.day.app/mock-device-key/放饭啦?group=提醒&sound=bell";
        var officialEndpoint = new Uri("https://api.day.app/push");
        Uri endpoint;
        string key;
        Check(Bark.TryParse(fakeUrl, out endpoint, out key) && endpoint.AbsoluteUri == "https://bark.example.test/base/push" && key == fakeKey,
            "Complete Bark URL maps to its server prefix and device key");
        Uri ignoredEndpoint;
        string ignoredKey;
        foreach (string suffix in new[] { "", "/放饭啦", "/标题/正文", "/标题/副标题/正文?group=test&copy=hello", "?title=test&body=hello" })
            Check(Bark.TryParse("https://api.day.app/" + fakeKey + suffix, out ignoredEndpoint, out ignoredKey) &&
                ignoredEndpoint == officialEndpoint && ignoredKey == fakeKey, "Official Bark suffix and query do not change the key or endpoint");
        Check(Bark.TryParse("https://api.day.app.example.test/bark/mock-device-key", out ignoredEndpoint, out ignoredKey) &&
            ignoredEndpoint.AbsolutePath == "/bark/push" && ignoredKey == fakeKey, "Only official host uses the first segment as the key");
        Check(!Bark.TryParse("http://example.test/key", out ignoredEndpoint, out ignoredKey) &&
            !Bark.TryParse(Bark.DefaultUrl, out ignoredEndpoint, out ignoredKey), "Require HTTPS with a device key");

        string path = @"Software\PlatformClockTests-" + Guid.NewGuid().ToString("N");
        string marker = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".txt");
        var sample = Sample(Target.AddMinutes(-2));
        using (var settings = Registry.CurrentUser.CreateSubKey(path)) settings.SetValue("Source", 1);
        var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        int port = ((IPEndPoint)socket.LocalEndpoint).Port;
        socket.Stop();
        string loopback = "http://127.0.0.1:" + port + "/";
        try
        {
            using (var mock = new HttpListener())
            using (var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(3) })
            {
                mock.Prefixes.Add(loopback);
                mock.Start();
                int requests = 0;
                int submissions = 0;
                var mockTask = Task.Run(async delegate {
                    for (int i = 0; i < 3; i++)
                    {
                        var context = await mock.GetContextAsync().ConfigureAwait(false);
                        string json;
                        using (var reader = new StreamReader(context.Request.InputStream)) json = await reader.ReadToEndAsync().ConfigureAwait(false);
                        Check(context.Request.HttpMethod == "POST" && context.Request.Url.AbsolutePath == "/push" &&
                            context.Request.Url.Query.Length == 0 && !json.Contains("放饭啦") &&
                            context.Request.ContentType.StartsWith("application/json") && json.Contains("\"device_key\":\"" + fakeKey + "\"") &&
                            (i == 2 ? json.Contains("Bark 试发") : json.Contains("2026-12-10 20:00:00.250")),
                            "Mock gets platform clock text and the key in JSON on the derived /push endpoint");
                        Interlocked.Increment(ref requests);
                        byte[] response = System.Text.Encoding.UTF8.GetBytes(i != 1 ? "{\"code\":200}" : "{\"code\":400,\"message\":\"" + fakeUrl + "\"}");
                        context.Response.OutputStream.Write(response, 0, response.Length);
                        context.Response.Close();
                    }
                });
                Func<Uri, string, DateTimeOffset?, Task<string>> localSender = (destination, secret, time) => {
                    submissions++;
                    Check(destination == officialEndpoint && secret == fakeKey, "Configured Bark destination is parsed correctly");
                    return Bark.Send(client, new Uri(new Uri(loopback), destination.AbsolutePath), secret, time);
                };
                using (var form = new ClockForm(source => Task.FromResult(sample), path, localSender) { TopMost = true })
                {
                    form.Show();
                    Application.DoEvents();
                    var start = Field<Button>(form, "start");
                    var cancel = Field<Button>(form, "cancel");
                    var date = Field<ComboBox>(form, "dateMode");
                    Check(date.SelectedIndex == 0 && !Field<DateTimePicker>(form, "activityDate").Enabled, "Legacy settings default to Beijing today");
                    SetActivityTime(form, Target.DateTime);
                    date.SelectedIndex = 0;
                    SetSampleTime(sample, Target.AddDays(1).AddMinutes(-2));
                    Tick(form);
                    CaptureOverlay(form, "beijing-today");
                    start.PerformClick();
                    Check(Field<Countdown>(form, "activity").Target == Target.AddDays(1), "Today is derived from selected reference, not OS date");
                    Field<ComboBox>(form, "offsetMode").SelectedIndex = 2;
                    Field<TextBox>(form, "offsetMilliseconds").Text = "21600000";
                    start.PerformClick();
                    SetSampleTime(sample, Target.AddDays(2).AddHours(-19));
                    Tick(form);
                    Check(Field<Countdown>(form, "activity").Pending && Field<Countdown>(form, "activity").Target == Target.AddDays(1).AddHours(6) &&
                        Field<Label>(form, "actualTarget").Text.Contains("2026-12-12 02:00:00"), "Started date remains locked while countdown crosses Beijing midnight");
                    cancel.PerformClick();
                    Field<ComboBox>(form, "offsetMode").SelectedIndex = 0;
                    SetSampleTime(sample, Target.AddSeconds(1));
                    Tick(form);
                    start.PerformClick();
                    Check(Field<Countdown>(form, "activity") == null && Field<Label>(form, "activityMessage").Text.Contains("必须晚于"),
                        "Past target today is rejected without rolling to tomorrow");

                    SetActivityTime(form, Target.DateTime);
                    Field<ComboBox>(form, "offsetMode").SelectedIndex = 2;
                    Field<TextBox>(form, "offsetMilliseconds").Text = "250";
                    Field<ComboBox>(form, "early").SelectedIndex = 1;
                    var mode = Field<ComboBox>(form, "actionMode");
                    var url = Field<TextBox>(form, "barkUrl");
                    Check(!url.UseSystemPasswordChar && url.PasswordChar == '\0' && url.Text == "" &&
                        url.Top > Field<ComboBox>(form, "early").Bottom && url.Top < mode.Top,
                        "Bark starts empty and is placed between early reminder and arrival action");
                    CheckActionButtons(form, mode);
                    SetSampleTime(sample, Target.AddMinutes(-2));
                    url.Text = Bark.DefaultUrl;
                    Field<Button>(form, "saveConfig").PerformClick();
                    Check(Field<Label>(form, "activityMessage").Text.Contains("Bark 设备 ID"), "Invalid credential reports explicit save failure");
                    CaptureOverlay(form, "configuration-error");
                    start.PerformClick();
                    Check(Field<Label>(form, "activityMessage").Text.Contains("Bark 设备 ID") && Field<Countdown>(form, "activity") == null,
                        "Incomplete Bark link is rejected on start");
                    url.Text = fakeKey;
                    var status = Field<Label>(form, "barkStatus");
                    var adjusted = Target.AddMilliseconds(250);
                    Field<TextBox>(form, "programPath").Text = Application.ExecutablePath;
                    Field<TextBox>(form, "programArguments").Text = "--arrival-marker \"" + marker + "\"";
                    for (int i = 0; i < 2; i++)
                    {
                        mode.SelectedIndex = i;
                        url.Text = fakeKey;
                        SetSampleTime(sample, Target.AddMinutes(-2));
                        start.PerformClick();
                        if (i == 0) CaptureOverlay(form, "bark-and-activity-settings");
                        SetSampleTime(sample, adjusted.AddSeconds(-11));
                        Tick(form);
                        Check(requests == i, "No push before early threshold");
                        SetSampleTime(sample, adjusted.AddSeconds(-10));
                        Tick(form);
                        PumpUntil(() => i == 0 ? status.Text.Contains("已接受") : status.Text.Contains("通知失败"), 4000);
                        Check((i == 0 ? status.Text.Contains("已接受") : status.Text.Contains("通知失败")) &&
                            !status.Text.Contains(fakeKey) && requests == i + 1 && Field<Form>(form, "reminder") != null,
                            "Early Bark reports acceptance or failure without exposing secrets and keeps desktop reminder");
                        SetSampleTime(sample, adjusted.AddSeconds(-15));
                        Tick(form);
                        SetSampleTime(sample, adjusted);
                        Tick(form);
                        if (i == 1) PumpUntil(() => File.Exists(marker), 3000);
                        Check(requests == i + 1 && (i == 0 || File.Exists(marker)), "Due does not repeat Bark and the local program still runs");
                    }
                    mode.SelectedIndex = 0;
                    var early = Field<ComboBox>(form, "early");
                    early.SelectedIndex = 0;
                    SetSampleTime(sample, Target.AddMinutes(-2));
                    start.PerformClick();
                    SetSampleTime(sample, adjusted);
                    Tick(form);
                    Check(submissions == 2, "Disabled early reminder never sends Bark");
                    early.SelectedIndex = 1;
                    foreach (bool paused in new[] { false, true })
                    {
                        SetSampleTime(sample, adjusted.AddSeconds(paused ? -60 : -5));
                        start.PerformClick();
                        if (paused) Field<Countdown>(form, "activity").Update(null);
                        SetSampleTime(sample, adjusted.AddSeconds(-4));
                        Tick(form);
                        SetSampleTime(sample, adjusted);
                        Tick(form);
                        Check(submissions == 2, "Starting late or recovering after threshold never sends Bark");
                    }
                    url.Text = "";
                    SetSampleTime(sample, adjusted.AddSeconds(-60));
                    start.PerformClick();
                    SetSampleTime(sample, adjusted.AddSeconds(-10));
                    Tick(form);
                    Check(submissions == 2, "Blank Bark URL never sends");
                    SetSampleTime(sample, adjusted);
                    Tick(form);
                    cancel.PerformClick();
                    var trial = Field<Button>(form, "testBark");
                    Check(url.Right < trial.Left && trial.Bottom <= status.Top, "Trial button fits next to Bark URL above the status line");
                    trial.PerformClick();
                    Check(submissions == 2 && Field<Label>(form, "activityMessage").Text.Contains("请先输入"), "Blank trial is rejected without a request");
                    url.Text = Bark.DefaultUrl;
                    trial.PerformClick();
                    Check(submissions == 2 && Field<Label>(form, "activityMessage").Text.Contains("设备 ID"), "Invalid trial is rejected without a request");
                    url.Text = fakeKey;
                    trial.PerformClick();
                    PumpUntil(() => status.Text.Contains("试发") && status.Text.Contains("已接受"), 4000);
                    Check(submissions == 3 && requests == 3 && status.Text.Contains("已接受") && !status.Text.Contains(fakeKey) &&
                        Field<Countdown>(form, "activity") == null && Field<Form>(form, "reminder") == null,
                        "Trial uses current official URL without arming an activity or echoing credentials");
                    mockTask.GetAwaiter().GetResult();
                    CaptureOverlay(form, "bark-trial-result");
                    url.Text = fakeKey;
                    using (var settings = Registry.CurrentUser.OpenSubKey(path))
                        Check(settings.GetValue("ActivitySettings") == null, "Starting and completing activities never saves configuration");
                    Field<TextBox>(form, "programPath").Text = @"C:\example.exe";
                    Field<TextBox>(form, "programArguments").Text = "--example";
                    Field<TextBox>(form, "shortcutInput").Text = "F7";
                    Field<TextBox>(form, "clickX").Text = "-20";
                    Field<TextBox>(form, "clickY").Text = "40";
                    Field<Button>(form, "saveConfig").PerformClick();
                    Check(Field<Label>(form, "activityMessage").Text.Contains("已保存"), "Explicit save is allowed after the target time");
                    CaptureOverlay(form, "configuration-saved");
                    url.Text = "";
                    Field<ComboBox>(form, "minutes").SelectedIndex = 51;
                    form.Close();
                }
            }
            using (var settings = Registry.CurrentUser.CreateSubKey(path))
            {
                string stored = (string)settings.GetValue("ActivitySettings");
                Check(stored.Contains("barkProtected") && !stored.Contains(fakeKey) && !stored.Contains("bark.example"), "Bark URL only exists as DPAPI ciphertext in persisted settings");
                settings.SetValue("ActivitySettings", stored.Replace("\"action\":\"0\"", "\"action\":\"4\""));
            }
            using (var reopened = new ClockForm(source => Task.FromResult(sample), path))
            {
                reopened.Show();
                Application.DoEvents();
                Check(Field<Countdown>(reopened, "activity") == null && Field<ArrivalAction>(reopened, "arrivalAction") == null &&
                    Field<ComboBox>(reopened, "actionMode").SelectedIndex == 0 && Field<TextBox>(reopened, "barkUrl").Text == fakeKey &&
                    !Field<TextBox>(reopened, "barkUrl").UseSystemPasswordChar && Field<TextBox>(reopened, "barkUrl").PasswordChar == '\0' &&
                    Field<ComboBox>(reopened, "dateMode").SelectedIndex == 1 && Field<DateTimePicker>(reopened, "activityDate").Value.Date == Target.Date &&
                    Field<ComboBox>(reopened, "hours").SelectedIndex == 20 && Field<ComboBox>(reopened, "minutes").SelectedIndex == 0 &&
                    Field<ComboBox>(reopened, "seconds").SelectedIndex == 0 && Field<TextBox>(reopened, "offsetMilliseconds").Text == "250" &&
                    Field<ComboBox>(reopened, "early").SelectedIndex == 1 && Field<TextBox>(reopened, "programArguments").Text == "--example" &&
                    Field<TextBox>(reopened, "shortcutInput").Text == "F7" && Field<TextBox>(reopened, "clickX").Text == "-20", "Restart restores settings without arming any action");
                reopened.Close();
            }
            foreach (string oldUrl in new[] { officialUrl, fakeUrl })
            {
                string encrypted = Convert.ToBase64String(System.Security.Cryptography.ProtectedData.Protect(System.Text.Encoding.UTF8.GetBytes(oldUrl),
                    null, System.Security.Cryptography.DataProtectionScope.CurrentUser));
                using (var settings = Registry.CurrentUser.CreateSubKey(path))
                    settings.SetValue("ActivitySettings", "{\"barkProtected\":\"" + encrypted + "\"}");
                using (var migrated = new ClockForm(source => Task.FromResult(sample), path))
                {
                    var input = Field<TextBox>(migrated, "barkUrl");
                    var read = typeof(ClockForm).GetMethod("ReadBark", BindingFlags.Instance | BindingFlags.NonPublic);
                    object[] values = { null, null, false };
                    Check(input.Text == fakeKey && (bool)read.Invoke(migrated, values) &&
                        (Uri)values[0] == (oldUrl == officialUrl ? officialEndpoint : endpoint), "Legacy URL restores the ID and its correct endpoint");
                    input.Text = "new-device-id";
                    Check((bool)read.Invoke(migrated, values) && (Uri)values[0] == officialEndpoint, "Editing the ID selects the official endpoint");
                }
            }
            string bare = Convert.ToBase64String(System.Security.Cryptography.ProtectedData.Protect(System.Text.Encoding.UTF8.GetBytes(Bark.DefaultUrl),
                null, System.Security.Cryptography.DataProtectionScope.CurrentUser));
            using (var settings = Registry.CurrentUser.CreateSubKey(path))
                settings.SetValue("ActivitySettings", "{\"action\":\"4\",\"barkProtected\":\"" + bare + "\"}");
            using (var legacy = new ClockForm(source => Task.FromResult(sample), path))
                Check(Field<TextBox>(legacy, "barkUrl").Text == "" && Field<ComboBox>(legacy, "actionMode").SelectedIndex == 0,
                    "Legacy bare server URL migrates to empty and old action falls back to the desktop");
            using (var settings = Registry.CurrentUser.CreateSubKey(path))
                settings.SetValue("ActivitySettings", "{\"hour\":\"999\",\"minute\":\"42\",\"action\":\"2\",\"activate\":\"1\",\"windowTitle\":\"Missing\",\"windowProcess\":\"Missing\",\"barkProtected\":\"bad!\"}");
            using (var recovered = new ClockForm(source => Task.FromResult(sample), path))
            {
                recovered.Show();
                Application.DoEvents();
                Check(Field<ComboBox>(recovered, "minutes").SelectedIndex == 42 && Field<ComboBox>(recovered, "hours").SelectedIndex < 24 &&
                    Field<TextBox>(recovered, "barkUrl").Text == "" && Field<ComboBox>(recovered, "targetWindow").SelectedIndex < 0 &&
                    Field<Label>(recovered, "activityMessage").Text.Contains("重新选择"), "Invalid fields recover independently and missing target requires reselection");
                recovered.Close();
            }
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(path, false); File.Delete(marker); }
        Console.WriteLine("Beijing date mode, settings recovery, DPAPI and loopback Bark requests passed.");
    }

    static void TestOffsetClick()
    {
        string path = @"Software\PlatformClockTests-" + Guid.NewGuid().ToString("N");
        var sample = Sample(Target.AddMinutes(-2));
        var originalPointer = Cursor.Position;
        using (var key = Registry.CurrentUser.CreateSubKey(path)) key.SetValue("Source", 1);
        try
        {
            using (var fixture = new Form { Text = "平台时钟点击测试窗口", TopMost = true,
                StartPosition = FormStartPosition.Manual, Bounds = new Rectangle(26, 40, 240, 155) })
            using (var form = new ClockForm(source => Task.FromResult(sample), path) { TopMost = true })
            {
                int clicks = 0;
                fixture.MouseUp += delegate(object sender, MouseEventArgs e) { if (e.Button == MouseButtons.Left) clicks++; };
                form.Show();
                fixture.Show();
                Application.DoEvents();
                Point point = fixture.PointToScreen(new Point(60, 55));
                Check(DesktopKeys.IsScreenPoint(point) && !DesktopKeys.IsScreenPoint(new Point(int.MinValue, int.MinValue)),
                    "Physical screen check accepts real monitor point and rejects uncovered point");
                var offsetMode = Field<ComboBox>(form, "offsetMode");
                var offset = Field<TextBox>(form, "offsetMilliseconds");
                var preview = Field<Label>(form, "actualTarget");
                var message = Field<Label>(form, "activityMessage");
                var start = Field<Button>(form, "start");
                Check(offsetMode.SelectedIndex == 0 && !offset.Enabled, "Offset defaults off");
                SetActivityTime(form, Target.Date.AddDays(1));
                offsetMode.SelectedIndex = 1;
                offset.Text = "250";
                Check(preview.Text.Contains("2026-12-10 23:59:59.750"), "Preview shows the adjusted date across midnight");
                CaptureOverlay(form, "offset-across-midnight");
                offset.Text = long.MaxValue.ToString();
                start.PerformClick();
                Check(message.ForeColor.R > message.ForeColor.G && message.Text.Contains("超出") && Field<Countdown>(form, "activity") == null,
                    "Offset overflow is red and cannot start");
                offset.Text = "abc";
                start.PerformClick();
                Check(message.Text.Contains("非负整数"), "Invalid milliseconds rejected on start");
                SetActivityTime(form, Target.DateTime);
                offset.Text = "120001";
                start.PerformClick();
                Check(message.Text.Contains("必须晚于"), "Reject adjusted target in the past");
                offsetMode.SelectedIndex = 2;
                offset.Text = "250";
                Field<ComboBox>(form, "actionMode").SelectedIndex = 3;
                var panel = Field<Panel>(form, "clickOptions");
                CheckActionButtons(form, panel);
                var x = Field<TextBox>(form, "clickX");
                var y = Field<TextBox>(form, "clickY");
                x.Text = "-2147483648";
                y.Text = "-2147483648";
                start.PerformClick();
                Check(message.Text.Contains("不在当前"), "Signed coordinate is parsed and an uncovered point is rejected");
                x.Text = "1.5";
                start.PerformClick();
                Check(message.Text.Contains("有效的整数"), "Fractional coordinate is rejected");
                var pick = (Button)panel.Controls["pickPoint"];
                AnswerPointPicker(pick, point, Keys.Escape);
                Check(x.Text == "1.5" && clicks == 0, "Escape preserves input and does not click");
                AnswerPointPicker(pick, point, Keys.Enter);
                Check(x.Text == point.X.ToString() && y.Text == point.Y.ToString() && clicks == 0,
                    "Enter selects physical coordinates with no click");
                var trial = (Button)panel.Controls["testClick"];
                Check(GetAncestor(WindowFromPoint(point), 2) == fixture.Handle, "Trial click targets the dedicated test window");
                trial.PerformClick();
                PumpUntil(() => clicks == 1 && trial.Enabled, 1200);
                Point trialPointer;
                Check(clicks == 1 && DesktopKeys.ReadPointer(out trialPointer) && trialPointer == point &&
                    Field<Countdown>(form, "activity") == null &&
                    Field<Label>(form, "actionStatus").Text.StartsWith("试点 · 已点击屏幕"),
                    "Trial clicks once, leaves the pointer at the target, and does not start an activity");
                clicks = 0;
                start.PerformClick();
                var adjusted = Target.AddMilliseconds(250);
                Check(Field<Countdown>(form, "activity").Target == adjusted, "Activity uses adjusted target");
                CaptureOverlay(form, "click-action-and-offset");
                SetSampleTime(sample, adjusted.AddSeconds(-31));
                Tick(form);
                Check(Field<Form>(form, "reminder") == null, "No early reminder before adjusted threshold");
                SetSampleTime(sample, adjusted.AddSeconds(-30));
                Tick(form);
                Check(Field<Form>(form, "reminder").Text == "活动即将开始" && clicks == 0, "Early reminder uses adjusted threshold");
                SetSampleTime(sample, adjusted.AddMilliseconds(-100));
                Tick(form);
                Check(clicks == 0 && Field<Countdown>(form, "activity").Pending, "No click before adjusted target");
                var hit = GetAncestor(WindowFromPoint(point), 2);
                Check(hit == fixture.Handle, "Only send a click to the dedicated test window");
                SetSampleTime(sample, adjusted);
                Tick(form);
                PumpUntil(() => clicks == 1 && Field<Form>(form, "reminder") != null, 1200);
                Point actual;
                Check(clicks == 1 && DesktopKeys.ReadPointer(out actual) && actual == point &&
                    Field<Label>(form, "actionStatus").Text.StartsWith("已点击屏幕"), "Due click happens once and leaves the cursor at the chosen point");
                CaptureOverlay(form, "click-action-result");
                SetSampleTime(sample, adjusted.AddSeconds(-1));
                Tick(form);
                SetSampleTime(sample, adjusted.AddSeconds(1));
                Tick(form);
                Application.DoEvents();
                Check(clicks == 1, "Clock rollback cannot repeat the click");
                SetSampleTime(sample, Target.AddMinutes(-2));
                start.PerformClick();
                Field<ArrivalAction>(form, "arrivalAction").ClickPoint = new Point(int.MinValue, int.MinValue);
                SetSampleTime(sample, adjusted);
                Tick(form);
                Check(clicks == 1 && Field<Label>(form, "actionStatus").Text.Contains("不在当前任一屏幕"),
                    "Point is revalidated at execution and skipped when no screen covers it");
                SetSampleTime(sample, Target.AddMinutes(-2));
                start.PerformClick();
                Field<Countdown>(form, "activity").Update(null);
                SetSampleTime(sample, adjusted.AddSeconds(20));
                Tick(form);
                Application.DoEvents();
                Check(clicks == 1 && Field<Label>(form, "actionStatus").Text.StartsWith("已跳过动作"), "Late calibration recovery never clicks");
                form.Close();
            }
        }
        finally
        {
            Cursor.Position = originalPointer;
            Registry.CurrentUser.DeleteSubKeyTree(path, false);
        }
        Console.WriteLine("Millisecond offsets, screen picker, and one physical click at the adjusted target passed.");
    }

    static void AnswerPointPicker(Button button, Point point, Keys key)
    {
        bool answered = false;
        using (var timer = new System.Windows.Forms.Timer { Interval = 120 })
        {
            timer.Tick += delegate {
                var dialog = Application.OpenForms.Cast<Form>().FirstOrDefault(form => form.Text == "取屏幕坐标");
                if (dialog == null) return;
                timer.Stop();
                Cursor.Position = point;
                var read = dialog.GetType().GetMethod("ReadCoordinates", BindingFlags.Instance | BindingFlags.NonPublic);
                read.Invoke(dialog, null);
                if (key == Keys.Enter) CaptureOverlay(dialog, "screen-point-picker");
                var handleKey = dialog.GetType().GetMethod("ProcessCmdKey", BindingFlags.Instance | BindingFlags.NonPublic);
                answered = (bool)handleKey.Invoke(dialog, new object[] { new Message(), key });
            };
            timer.Start();
            button.PerformClick();
        }
        Check(answered, "Point picker handles Enter/Escape");
    }

    static void CheckActionButtons(ClockForm form, Control lastOption)
    {
        var start = Field<Button>(form, "start");
        var cancel = Field<Button>(form, "cancel");
        var status = Field<Label>(form, "activityStatus");
        var message = Field<Label>(form, "activityMessage");
        var result = Field<Label>(form, "actionStatus");
        var save = Field<Button>(form, "saveConfig");
        Check(lastOption.Visible && lastOption.Bottom <= start.Top && start.Top == cancel.Top &&
            save.Top == start.Top && save.Right < start.Left &&
            start.Width == cancel.Width && start.Height == cancel.Height && start.Right < cancel.Left &&
            cancel.Bottom < status.Top && status.Bottom <= message.Top && message.Bottom <= result.Top,
            "Activity button row follows options and precedes all status text");
    }

    static void TestScaledMainLayout()
    {
        string path = @"Software\PlatformClockTests-" + Guid.NewGuid().ToString("N");
        foreach (float scale in new[] { 1.25f, 1.5f })
        {
            using (var form = new ClockForm(source => Task.FromResult(Sample(Target)), path))
            {
                form.Show();
                Application.DoEvents();
                form.Scale(new SizeF(scale, scale));
                typeof(ClockForm).GetField("layoutScale", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(form, scale);
                var mode = Field<ComboBox>(form, "actionMode");
                var options = new Control[] { mode, Field<Panel>(form, "programOptions"), Field<Panel>(form, "keyOptions"), Field<Panel>(form, "clickOptions") };
                for (int i = 0; i < options.Length; i++)
                {
                    mode.SelectedIndex = i;
                    typeof(ClockForm).GetMethod("LayoutActionOptions", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(form, null);
                    CheckActionButtons(form, options[i]);
                    var early = Field<ComboBox>(form, "early");
                    var bark = Field<TextBox>(form, "barkUrl");
                    Check(early.Bottom <= bark.Top && bark.Bottom <= mode.Top, "Bark and reminder rows do not overlap at scaled dimensions");
                }
                form.Close();
            }
        }
        Console.WriteLine("Main-window layout geometry passed at simulated 125% and 150% scaling.");
    }

    static void MakeTestWindowForeground(Form window)
    {
        window.Activate();
        if (GetForegroundWindow() == window.Handle) return;
        var point = window.PointToScreen(new Point(9, 9));
        Check(GetAncestor(WindowFromPoint(point), 2) == window.Handle, "Only click inside the unobstructed test fixture");
        var previous = Cursor.Position;
        try
        {
            Cursor.Position = point;
            mouse_event(2, 0, 0, 0, UIntPtr.Zero);
            mouse_event(4, 0, 0, 0, UIntPtr.Zero);
            PumpUntil(() => GetForegroundWindow() == window.Handle, 500);
            Application.DoEvents();
        }
        finally { Cursor.Position = previous; }
        Check(GetForegroundWindow() == window.Handle, "Test could not bring its own fixture to the foreground");
    }
}
