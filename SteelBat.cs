// SteelBat - a Windows tray icon that shows the battery of a SteelSeries Arctis Nova 5 headset.
// Written for C# 5 so it compiles with the csc.exe that ships with Windows (see build.ps1).

using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

[assembly: AssemblyTitle("SteelBat")]
[assembly: AssemblyProduct("SteelBat")]
[assembly: AssemblyDescription("Headset battery in the Windows tray")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace SteelBat
{
    // ---- Reading the battery from the headset's USB dongle ----

    enum HeadsetState { NoDongle, NoReply, Off, On, Charging }

    class Reading
    {
        public HeadsetState State;
        public int Level; // percent, only meaningful for On and Charging
        public int LastLevel = -1; // the last percent seen, or -1; shown in gray while there is no live one
        public string Name = "Arctis Nova 5";

        public bool HasLevel
        {
            get { return State == HeadsetState.On || State == HeadsetState.Charging; }
        }

        // What the icon shows: the live level, else the last one, else -1.
        public int ShownLevel
        {
            get { return HasLevel ? Level : LastLevel; }
        }

        public string Describe()
        {
            string last = LastLevel >= 0 ? " (last: " + LastLevel + "%)" : "";
            switch (State)
            {
                case HeadsetState.On: return "Battery: " + Level + "%";
                case HeadsetState.Charging: return "Battery: " + Level + "% (charging)";
                case HeadsetState.Off: return "Headset is off" + last;
                case HeadsetState.NoReply: return "Headset not responding" + last;
                default: return "Headset not connected" + last;
            }
        }
    }

    static class Headset
    {
        [StructLayout(LayoutKind.Sequential)]
        struct HidCaps
        {
            public ushort Usage, UsagePage, InputLength, OutputLength, FeatureLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 27)] public ushort[] Rest;
        }

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_Interface_List_SizeW(out int length, ref Guid interfaceClass, string deviceId, int flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_Interface_ListW(ref Guid interfaceClass, string deviceId, [Out] char[] buffer, int length, int flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll")] static extern bool CancelIoEx(SafeFileHandle handle, IntPtr overlapped);
        [DllImport("hid.dll")] static extern bool HidD_GetPreparsedData(SafeFileHandle handle, out IntPtr data);
        [DllImport("hid.dll")] static extern bool HidD_FreePreparsedData(IntPtr data);
        [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr data, out HidCaps caps);

        const byte StatusReport = 0xB0;
        const int TimeoutMs = 1500;

        // Blocks for up to a few seconds when the headset doesn't answer, so call it off the UI thread.
        public static Reading Read()
        {
            var result = new Reading { State = HeadsetState.NoDongle };
            try
            {
                foreach (var path in HidPaths())
                {
                    string p = path.ToLowerInvariant();
                    if (!p.Contains("vid_1038") || !p.Contains("mi_03")) continue;
                    string name = p.Contains("pid_2232") ? "Arctis Nova 5" : p.Contains("pid_2253") ? "Arctis Nova 5X" : null;
                    if (name == null) continue;

                    result = new Reading { State = HeadsetState.NoReply, Name = name };
                    try
                    {
                        if (Query(path, result)) return result;
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }
            return result;
        }

        static string[] HidPaths()
        {
            var hid = new Guid("4d1e55b2-f16f-11cf-88cb-001111000030");
            int length;
            if (CM_Get_Device_Interface_List_SizeW(out length, ref hid, null, 0) != 0) return new string[0];
            var buffer = new char[length];
            if (CM_Get_Device_Interface_ListW(ref hid, null, buffer, length, 0) != 0) return new string[0];
            return new string(buffer).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
        }

        static bool Query(string path, Reading result)
        {
            // Read and write, shared with other apps (SteelSeries GG), overlapped so reads can time out.
            using (var handle = CreateFileW(path, 0xC0000000, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero))
            {
                if (handle.IsInvalid) return false;
                IntPtr data;
                HidCaps caps;
                if (!HidD_GetPreparsedData(handle, out data)) return false;
                HidP_GetCaps(data, out caps);
                HidD_FreePreparsedData(data);
                if (caps.UsagePage != 0xFFC0 || caps.Usage != 1 || caps.InputLength < 6 || caps.OutputLength < 2) return false;

                using (var stream = new FileStream(handle, FileAccess.ReadWrite, 1, true))
                {
                    // Byte 0 is the HID report number (always 0), then the status command.
                    var request = new byte[caps.OutputLength];
                    request[1] = StatusReport;
                    if (!Finish(handle, stream.WriteAsync(request, 0, request.Length), TimeoutMs)) return false;

                    // Other reports (volume wheel, buttons) can arrive first: skip them.
                    var clock = Stopwatch.StartNew();
                    while (clock.ElapsedMilliseconds < TimeoutMs)
                    {
                        var reply = new byte[caps.InputLength];
                        if (!Finish(handle, stream.ReadAsync(reply, 0, reply.Length), TimeoutMs - (int)clock.ElapsedMilliseconds)) return false;
                        if (reply[1] != StatusReport) continue;
                        Parse(reply, result);
                        return true;
                    }
                }
            }
            return false;
        }

        static bool Finish(SafeFileHandle handle, System.Threading.Tasks.Task task, int ms)
        {
            if (task.Wait(Math.Max(ms, 1))) return true;
            CancelIoEx(handle, IntPtr.Zero);
            try { task.Wait(500); } catch { } // let the cancelled call end before the handle closes
            return false;
        }

        // Layout as documented by the HeadsetControl project (github.com/Sapd/HeadsetControl).
        static void Parse(byte[] reply, Reading result)
        {
            result.Level = Math.Min((int)reply[4], 100);
            result.State = reply[2] == 0x02 ? HeadsetState.Off : reply[5] == 0x01 ? HeadsetState.Charging : HeadsetState.On;
        }
    }

    // ---- Settings, stored in %APPDATA%\SteelBat\settings.ini ----

    static class Settings
    {
        static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SteelBat");
        static readonly string FilePath = Path.Combine(Folder, "settings.ini");

        public static readonly int[] WarnLevels = { 10, 15, 20, 30, 0 }; // 0 = never

        public static string IconStyle = Icons.Styles[0];
        public static int WarnAt = 20;
        public static int LastLevel = -1; // survives restarts, so the icon has a number while the headset is off

        public static void Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return;
                foreach (var line in File.ReadAllLines(FilePath))
                {
                    int eq = line.IndexOf('=');
                    if (eq < 1) continue;
                    string key = line.Substring(0, eq).Trim();
                    string value = line.Substring(eq + 1).Trim();
                    int number;
                    if (key == "IconStyle" && Array.IndexOf(Icons.Styles, value) >= 0) IconStyle = value;
                    else if (key == "WarnAt" && int.TryParse(value, out number) && Array.IndexOf(WarnLevels, number) >= 0) WarnAt = number;
                    else if (key == "LastLevel" && int.TryParse(value, out number) && number >= 0 && number <= 100) LastLevel = number;
                }
            }
            catch
            {
            }
        }

        public static void Save()
        {
            try
            {
                Directory.CreateDirectory(Folder);
                File.WriteAllLines(FilePath, new[] { "IconStyle=" + IconStyle, "WarnAt=" + WarnAt, "LastLevel=" + LastLevel });
            }
            catch
            {
            }
        }
    }

    // ---- "Start with Windows" via the per-user Run key ----

    static class Startup
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string ValueName = "SteelBat";

        static string Command
        {
            get { return "\"" + Application.ExecutablePath + "\""; }
        }

        public static bool Enabled
        {
            get
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunKey))
                {
                    return key != null && string.Equals(key.GetValue(ValueName) as string, Command, StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        public static void Set(bool enabled)
        {
            using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (enabled) key.SetValue(ValueName, Command);
                else key.DeleteValue(ValueName, false);
            }
        }
    }

    // ---- Hidden window: owns the tray menu and brings finished readings back to the UI thread ----

    class HiddenWindow : NativeWindow, IDisposable
    {
        [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        const int WM_READING = 0x8001; // WM_APP + 1

        public event EventHandler ReadingReady;
        readonly IntPtr target;

        public HiddenWindow()
        {
            CreateHandle(new CreateParams()); // invisible top-level window
            target = Handle;
        }

        // Safe to call from any thread.
        public void PostReading()
        {
            PostMessage(target, WM_READING, IntPtr.Zero, IntPtr.Zero);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_READING && ReadingReady != null) ReadingReady(this, EventArgs.Empty);
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            DestroyHandle();
        }
    }

    // ---- The real Windows popup menu, so it looks exactly like other tray apps and follows the theme ----

    class NativeMenu : IDisposable
    {
        [DllImport("user32.dll")] static extern IntPtr CreatePopupMenu();
        [DllImport("user32.dll")] static extern bool DestroyMenu(IntPtr menu);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool AppendMenu(IntPtr menu, uint flags, UIntPtr id, string text);
        [DllImport("user32.dll")] static extern int TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr hwnd, IntPtr tpm);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
        [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        // Undocumented uxtheme exports (Windows 10 1903+) that let Win32 menus use dark mode.
        [DllImport("uxtheme.dll", EntryPoint = "#135")] static extern int SetPreferredAppMode(int mode);
        [DllImport("uxtheme.dll", EntryPoint = "#136")] static extern void FlushMenuThemes();

        const uint MF_GRAYED = 0x1, MF_CHECKED = 0x8, MF_POPUP = 0x10, MF_SEPARATOR = 0x800;
        const uint TPM_RIGHTBUTTON = 0x2, TPM_NONOTIFY = 0x80, TPM_RETURNCMD = 0x100;

        readonly IntPtr handle = CreatePopupMenu();
        bool owned = true;

        // Follow the Windows light/dark app theme.
        public static void UseSystemTheme()
        {
            try
            {
                SetPreferredAppMode(1); // AllowDark: dark when Windows is in dark mode
                FlushMenuThemes();
            }
            catch
            {
            }
        }

        public void Add(int id, string text, bool enabled, bool isChecked)
        {
            AppendMenu(handle, (enabled ? 0 : MF_GRAYED) | (isChecked ? MF_CHECKED : 0), (UIntPtr)(uint)id, text);
        }

        public void AddSeparator()
        {
            AppendMenu(handle, MF_SEPARATOR, UIntPtr.Zero, null);
        }

        public void AddSubmenu(string text, NativeMenu submenu)
        {
            AppendMenu(handle, MF_POPUP, (UIntPtr)(ulong)submenu.handle.ToInt64(), text);
            submenu.owned = false; // destroyed together with this menu
        }

        // Shows the menu at the cursor and returns the chosen id, or 0 if dismissed.
        public int Show(IntPtr owner)
        {
            SetForegroundWindow(owner);
            Point p = Cursor.Position;
            int id = TrackPopupMenuEx(handle, TPM_RIGHTBUTTON | TPM_NONOTIFY | TPM_RETURNCMD, p.X, p.Y, owner, IntPtr.Zero);
            PostMessage(owner, 0, IntPtr.Zero, IntPtr.Zero); // WM_NULL, so the menu closes properly next time
            return id;
        }

        public void Dispose()
        {
            if (owned) DestroyMenu(handle);
        }
    }

    // ---- Tray icons, drawn in code so there are no image files to ship ----

    static class Icons
    {
        public static readonly string[] Styles = { "Percent", "Battery" };
        public static readonly string[] StyleNames = { "Percent", "Battery" };

        public static bool LightTaskbar()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                    return key != null && Convert.ToInt32(key.GetValue("SystemUsesLightTheme", 0)) == 1;
            }
            catch
            {
                return false;
            }
        }

        public static Icon Build(string style, bool light, Reading reading)
        {
            using (var bmp = Draw(style, light, reading, SystemInformation.SmallIconSize.Width))
                return ToIcon(bmp);
        }

        // Bitmap.GetHicon darkens see-through pixels and the taskbar then does it again, which makes
        // soft edges faint and jagged. Writing the .ico data ourselves keeps the colors as drawn.
        static Icon ToIcon(Bitmap bmp)
        {
            int size = bmp.Width, maskBytes = (size + 31) / 32 * 4 * size;
            using (var data = new MemoryStream())
            using (var w = new BinaryWriter(data))
            {
                w.Write((short)0); w.Write((short)1); w.Write((short)1);           // .ico file with one image
                w.Write((byte)size); w.Write((byte)size); w.Write((short)0);
                w.Write((short)1); w.Write((short)32);
                w.Write(40 + size * size * 4 + maskBytes); w.Write(22);
                w.Write(40); w.Write(size); w.Write(size * 2);                     // BITMAPINFOHEADER
                w.Write((short)1); w.Write((short)32);
                for (int i = 0; i < 6; i++) w.Write(0);
                for (int y = size - 1; y >= 0; y--)                                // bottom row first
                    for (int x = 0; x < size; x++) w.Write(bmp.GetPixel(x, y).ToArgb());
                w.Write(new byte[maskBytes]);                                      // unused: alpha does the job
                w.Flush();
                data.Position = 0;
                return new Icon(data, size, size);
            }
        }

        public static Bitmap Draw(string style, bool light, Reading reading, int size)
        {
            Color bright = light ? Color.FromArgb(25, 25, 25) : Color.White;
            Color faint = light ? Color.FromArgb(150, 150, 150) : Color.FromArgb(110, 110, 110);
            Color green = light ? Color.FromArgb(0, 140, 65) : Color.FromArgb(46, 204, 113);
            Color red = light ? Color.FromArgb(205, 45, 30) : Color.FromArgb(255, 92, 74);

            // Plain like the other tray icons. Color only when it says something: green charging, red low, gray when not live.
            Color color = !reading.HasLevel ? faint : reading.State == HeadsetState.Charging ? green : reading.Level <= 20 ? red : bright;

            var bmp = new Bitmap(size, size);
            using (var g = Graphics.FromImage(bmp))
            {
                if (style == "Battery") Battery(g, size, reading, reading.HasLevel ? bright : faint, color);
                else Percent(bmp, g, size, reading, color, light);
            }
            return bmp;
        }

        // The number, drawn to match the taskbar clock.
        static void Percent(Bitmap bmp, Graphics g, int size, Reading r, Color color, bool light)
        {
            if (r.ShownLevel < 0)
            {
                int h = Math.Max(1, (int)Math.Round(size / 16f));
                using (var brush = new SolidBrush(color)) g.FillRectangle(brush, size / 4, size / 2, size - size / 4 * 2, h);
                return;
            }
            string text = r.ShownLevel.ToString();
            int em = (int)Math.Round(size * 0.75f); // the clock is 12px next to 16px icons
            int gap = Math.Max(1, (int)Math.Round(size / 16f));
            var digits = new Bitmap[text.Length];
            try
            {
                int width;
                do // only 100 needs to shrink to fit
                {
                    width = -gap;
                    for (int i = 0; i < text.Length; i++)
                    {
                        if (digits[i] != null) digits[i].Dispose();
                        digits[i] = ClockDigit(text[i], em, gap);
                        width += digits[i].Width + gap;
                    }
                    em--;
                } while (width > size && em > 5);
                int left = Math.Max(0, (size - width) / 2);
                foreach (var digit in digits)
                {
                    int top = size * 3 / 4 - digit.Height; // same baseline as the clock
                    for (int y = 0; y < digit.Height; y++)
                        for (int x = 0; x < digit.Width; x++)
                        {
                            double a = digit.GetPixel(x, y).G / 255.0;
                            if (!light) a = Math.Pow(a, 0.6); // Windows thickens light text on dark a little
                            if (a > 0 && left + x < size) bmp.SetPixel(left + x, top + y, Color.FromArgb((int)Math.Round(a * 255), color));
                        }
                    left += digit.Width + gap;
                }
            }
            finally
            {
                foreach (var digit in digits)
                    if (digit != null) digit.Dispose();
            }
        }

        // One digit, white on black, cropped to its ink. Tries a few sub-pixel offsets and keeps the sharpest.
        static Bitmap ClockDigit(char c, int em, int line)
        {
            Bitmap best = null;
            double bestScore = -1;
            using (var font = ClockFont(em))
                for (int step = 0; step < 4; step++)
                    using (var stage = new Bitmap(em * 3, em * 3))
                    {
                        using (var g = Graphics.FromImage(stage))
                        {
                            g.Clear(Color.Black);
                            g.TextRenderingHint = TextRenderingHint.AntiAlias;
                            g.TextContrast = 0;
                            g.DrawString(c.ToString(), font, Brushes.White, em + step * 0.25f, em / 2, StringFormat.GenericTypographic);
                        }
                        Rectangle ink = Ink(stage);
                        if (c == '1' && font.Name != "Segoe UI")
                        {
                            // The clock's 1 stands on a small foot, which GDI+ can't reach in this font.
                            int stem = ink.Right - 1, half = Math.Max(1, (int)Math.Round(em / 6f));
                            using (var g = Graphics.FromImage(stage))
                                g.FillRectangle(Brushes.White, stem - (line - 1) / 2 - half, ink.Bottom - line, half * 2 + line, line);
                            ink = Ink(stage);
                        }
                        double score = 0;
                        for (int y = ink.Top; y < ink.Bottom; y++)
                            for (int x = ink.Left; x < ink.Right; x++) score += Math.Pow(stage.GetPixel(x, y).G / 255.0 - 0.5, 2);
                        score /= ink.Width * ink.Height;
                        if (score <= bestScore) continue;
                        bestScore = score;
                        if (best != null) best.Dispose();
                        best = stage.Clone(ink, stage.PixelFormat);
                    }
            return best;
        }

        static Rectangle Ink(Bitmap b)
        {
            int left = b.Width, top = b.Height, right = 0, bottom = 0;
            for (int y = 0; y < b.Height; y++)
                for (int x = 0; x < b.Width; x++)
                    if (b.GetPixel(x, y).G > 40)
                    {
                        left = Math.Min(left, x);
                        top = Math.Min(top, y);
                        right = Math.Max(right, x + 1);
                        bottom = Math.Max(bottom, y + 1);
                    }
            return Rectangle.FromLTRB(left, top, right, bottom);
        }

        static Font ClockFont(int em)
        {
            var font = new Font("Segoe UI Variable Small", em, FontStyle.Regular, GraphicsUnit.Pixel);
            if (font.Name.StartsWith("Segoe UI")) return font;
            font.Dispose();
            return new Font("Segoe UI", em, FontStyle.Regular, GraphicsUnit.Pixel); // Windows 10
        }

        // Lines sit on whole pixels, so the outline stays thin and sharp like the Windows icons.
        static void Battery(Graphics g, int size, Reading r, Color outline, Color color)
        {
            int u = Math.Max(1, (int)Math.Round(size / 16f)); // line width
            int w = size - 2 * u, h = (int)Math.Round(size * 0.5625f), y = (size - h) / 2;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            using (var pen = new Pen(outline, u))
            using (var body = Rounded(u / 2f, y + u / 2f, w - u, h - u, 2 * u))
                g.DrawPath(pen, body);
            using (var brush = new SolidBrush(outline))
                g.FillRectangle(brush, w + u * 0.5f, y + h / 3, u, h - h / 3 * 2);
            if (r.ShownLevel <= 0) return;
            float fill = Math.Max((w - 4 * u) * r.ShownLevel / 100f, u);
            using (var brush = new SolidBrush(color))
                g.FillRectangle(brush, 2 * u, y + 2 * u, (float)Math.Round(fill), h - 4 * u);
        }

        static GraphicsPath Rounded(float x, float y, float w, float h, float radius)
        {
            float d = Math.Min(radius * 2, Math.Min(w, h));
            var path = new GraphicsPath();
            path.AddArc(x, y, d, d, 180, 90);
            path.AddArc(x + w - d, y, d, d, 270, 90);
            path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
            path.AddArc(x, y + h - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    // ---- The tray app ----

    class TrayApp : ApplicationContext
    {
        const int CmdRefresh = 1, CmdStartup = 2, CmdSoundSettings = 3, CmdExit = 4;
        const int CmdStyleFirst = 100, CmdWarnFirst = 200;
        const int PollMs = 15000;
        const int MissesAllowed = 2; // keep showing the last level through a missed reply or two

        readonly NotifyIcon tray;
        readonly HiddenWindow window;
        readonly System.Windows.Forms.Timer timer;
        Icon icon;
        string iconKey;
        Reading current = new Reading { State = HeadsetState.NoDongle };
        volatile Reading incoming;
        bool reading, announce, warned, firstReadDone;
        int misses;

        public TrayApp()
        {
            Settings.Load();
            current.LastLevel = Settings.LastLevel;
            window = new HiddenWindow();
            window.ReadingReady += delegate { ApplyReading(); };

            tray = new NotifyIcon();
            tray.MouseClick += delegate(object s, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left) Refresh(true);
                else if (e.Button == MouseButtons.Right) ShowMenu();
            };
            RefreshIcon();
            tray.Visible = true;

            timer = new System.Windows.Forms.Timer { Interval = PollMs };
            timer.Tick += delegate { Refresh(false); };
            timer.Start();
            Refresh(false);
        }

        // Asks the headset in the background. With announce set, the answer is also shown as a notification.
        void Refresh(bool announceResult)
        {
            announce |= announceResult;
            if (reading) return;
            reading = true;
            ThreadPool.QueueUserWorkItem(delegate
            {
                incoming = Headset.Read();
                window.PostReading();
            });
        }

        void ApplyReading()
        {
            reading = false;
            firstReadDone = true;
            Reading next = incoming;
            if (next.HasLevel && next.Level != Settings.LastLevel)
            {
                Settings.LastLevel = next.Level;
                Settings.Save();
            }
            next.LastLevel = Settings.LastLevel;
            misses = next.State == HeadsetState.NoReply ? misses + 1 : 0;
            if (misses == 0 || misses > MissesAllowed || !current.HasLevel) current = next;
            RefreshIcon();

            if (announce)
            {
                announce = false;
                Notify(current.Describe(), ToolTipIcon.None);
            }
            WarnIfLow();
        }

        // Warns once per discharge. Charging, or climbing clear of the limit, arms it again.
        void WarnIfLow()
        {
            if (!current.HasLevel) return;
            if (current.State == HeadsetState.Charging || current.Level > Settings.WarnAt + 3) warned = false;
            else if (!warned && current.Level <= Settings.WarnAt)
            {
                warned = true;
                Notify("Headset battery is low: " + current.Level + "%", ToolTipIcon.Warning);
            }
        }

        void RefreshIcon()
        {
            // Redraw only when something visible changed, including the taskbar's light/dark theme.
            bool light = Icons.LightTaskbar();
            string text = firstReadDone ? current.Describe() + " - " + current.Name : "Reading headset battery...";
            string key = Settings.IconStyle + "|" + light + "|" + text;
            if (key == iconKey) return;
            iconKey = key;

            Icon old = icon;
            icon = Icons.Build(Settings.IconStyle, light, current);
            tray.Icon = icon;
            if (old != null) old.Dispose();
            tray.Text = text;
        }

        void ShowMenu()
        {
            NativeMenu.UseSystemTheme(); // re-read in case the theme changed
            int choice;

            using (var menu = new NativeMenu())
            {
                menu.Add(0, firstReadDone ? current.Describe() : "Reading battery...", false, false);
                menu.Add(CmdRefresh, "Refresh now", true, false);
                menu.AddSeparator();
                var styleMenu = new NativeMenu();
                for (int i = 0; i < Icons.Styles.Length; i++)
                    styleMenu.Add(CmdStyleFirst + i, Icons.StyleNames[i], true, Settings.IconStyle == Icons.Styles[i]);
                menu.AddSubmenu("Icon style", styleMenu);
                var warnMenu = new NativeMenu();
                for (int i = 0; i < Settings.WarnLevels.Length; i++)
                {
                    int at = Settings.WarnLevels[i];
                    if (at == 0) warnMenu.AddSeparator();
                    warnMenu.Add(CmdWarnFirst + i, at == 0 ? "Never" : "At " + at + "%", true, Settings.WarnAt == at);
                }
                menu.AddSubmenu("Low battery warning", warnMenu);
                menu.Add(CmdStartup, "Start with Windows", true, Startup.Enabled);
                menu.AddSeparator();
                menu.Add(CmdSoundSettings, "Sound settings", true, false);
                menu.Add(CmdExit, "Exit", true, false);

                choice = menu.Show(window.Handle);
            }

            switch (choice)
            {
                case CmdRefresh: Refresh(true); break;
                case CmdStartup: ToggleStartup(); break;
                case CmdSoundSettings: OpenSoundSettings(); break;
                case CmdExit: ExitThread(); break;
                default:
                    int styleIndex = choice - CmdStyleFirst;
                    if (styleIndex >= 0 && styleIndex < Icons.Styles.Length)
                    {
                        Settings.IconStyle = Icons.Styles[styleIndex];
                        Settings.Save();
                        RefreshIcon();
                    }
                    int warnIndex = choice - CmdWarnFirst;
                    if (warnIndex >= 0 && warnIndex < Settings.WarnLevels.Length)
                    {
                        Settings.WarnAt = Settings.WarnLevels[warnIndex];
                        Settings.Save();
                        warned = false;
                        WarnIfLow();
                    }
                    break;
            }
        }

        void ToggleStartup()
        {
            try
            {
                Startup.Set(!Startup.Enabled);
            }
            catch (Exception ex)
            {
                Notify("Couldn't change the startup setting: " + ex.Message, ToolTipIcon.Warning);
            }
        }

        static void OpenSoundSettings()
        {
            try
            {
                Process.Start("control.exe", "mmsys.cpl"); // opens the Playback tab
            }
            catch
            {
            }
        }

        void Notify(string message, ToolTipIcon toolTipIcon)
        {
            tray.ShowBalloonTip(2000, "SteelBat", message, toolTipIcon);
        }

        protected override void ExitThreadCore()
        {
            timer.Stop();
            window.Dispose();
            tray.Visible = false;
            tray.Dispose();
            base.ExitThreadCore();
        }
    }

    static class Program
    {
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main()
        {
            bool firstInstance;
            using (var mutex = new Mutex(true, @"Local\SteelBatTray", out firstInstance))
            {
                if (!firstInstance)
                {
                    MessageBox.Show("SteelBat is already running. Look for its icon next to the clock (it may be behind the ^ arrow).",
                        "SteelBat", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                SetProcessDPIAware();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new TrayApp());
            }
        }
    }
}
