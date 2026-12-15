using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using Microsoft.Win32;

class NetSwitchTray
{
    // ---- paths / config ----
    static string baseDir;
    static string stateFile;
    static string logFile;
    static string smartFile;
    static string configFile;
    static string selectionFile;
    static string ethName = "Ethernet";
    static string wifiName = "WiFi";
    static string wifiProfile = "";

    // ---- ui ----
    static NotifyIcon ni;
    static NetPanel panel;
    static Icon ethIcon, wifiIcon, noneIcon;
    static System.Windows.Forms.Timer showTimer;
    static System.Windows.Forms.Timer mainTimer;
    static Control uiInvoker;
    static TrayWatcher trayWatcher;

    // ---- state ----
    static bool smartEnabled = true;
    static bool ethSelected = true;
    static bool wifiSelected = true;
    static int highCount = 0;
    static int lowCount = 0;
    static bool autoToWifi = false;
    static DateTime busyUntil = DateTime.MinValue;
    static DateTime lastSwitchTime = DateTime.MinValue;
    static DateTime smartCooldownUntil = DateTime.MinValue;
    static string switchTarget = "";
    static DateTime switchRequestedAt = DateTime.MinValue;
    static DateTime switchDeadline = DateTime.MinValue;
    static string lastErrorShown = "";

    static Point clickPoint = Point.Empty;

    static long lastEthRecv = 0, lastEthSent = 0;
    static long lastWifiRecv = 0, lastWifiSent = 0;
    static long ethDownBps = 0, wifiDownBps = 0;
    static long speedDownBps = 0;
    static long speedUpBps = 0;
    static DateTime lastSample = DateTime.MinValue;

    const double START_MBPS = 7.0;
    const double STOP_MBPS = 1.5;
    const int START_TICKS = 6;   // ~6s at 1s tick
    const int STOP_TICKS = 16;   // ~16s at 1s tick

    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr hIcon);
    [DllImport("user32.dll")]
    static extern bool SetProcessDPIAware();
    [DllImport("iphlpapi.dll")]
    static extern uint GetBestInterface(uint destAddr, out uint bestIfIndex);

    [STAThread]
    static void Main()
    {
        bool created;
        using (var m = new Mutex(true, "NetSwitchTrayMutex_v2", out created))
        {
            if (!created) return;
            SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e)
            {
                try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "netswitch_tray_error.log"), DateTime.Now + " " + e.Exception + "\r\n"); } catch { }
            };

            baseDir = AppDomain.CurrentDomain.BaseDirectory;
            stateFile = Path.Combine(baseDir, "state.txt");
            logFile = Path.Combine(baseDir, "NetSwitch.log");
            smartFile = Path.Combine(baseDir, "smartmode.txt");
            configFile = Path.Combine(baseDir, "config.ini");
            selectionFile = Path.Combine(baseDir, "selection.txt");
            LoadConfig();
            LoadSelection();
            try { if (File.Exists(smartFile)) smartEnabled = File.ReadAllText(smartFile).Trim() != "0"; } catch { }

            uiInvoker = new Control();
            IntPtr invokerHandle = uiInvoker.Handle;

            ethIcon = MakeEthIcon();
            wifiIcon = MakeWifiIcon();
            noneIcon = MakeNoneIcon();

            panel = new NetPanel();
            panel.EthClicked += delegate { OnTileClick(true); };
            panel.WifiClicked += delegate { OnTileClick(false); };
            panel.SmartClicked += delegate { ToggleSmart(); };
            panel.LogClicked += delegate { try { Process.Start("notepad.exe", logFile); } catch { } };
            panel.ExitClicked += delegate { ExitApp(); };

            showTimer = new System.Windows.Forms.Timer();
            showTimer.Interval = 130;
            showTimer.Tick += delegate
            {
                showTimer.Stop();
                UpdateAll();
                panel.ShowAnchored(clickPoint);
            };

            ni = new NotifyIcon();
            ni.Icon = noneIcon;
            ni.Text = "网络切换";
            ni.Visible = true;
            ni.MouseClick += delegate(object s, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left || e.Button == MouseButtons.Right)
                {
                    clickPoint = Cursor.Position;
                    TogglePanel();
                }
            };

            // Re-register the tray icon automatically if Explorer (the taskbar) restarts.
            trayWatcher = new TrayWatcher();
            trayWatcher.TaskbarRestarted += delegate
            {
                try
                {
                    ni.Visible = false;
                    ni.Visible = true;
                    UpdateAll();
                }
                catch { }
            };

            mainTimer = new System.Windows.Forms.Timer();
            mainTimer.Interval = 1000;
            mainTimer.Tick += delegate { OnTick(); };
            mainTimer.Start();

            SampleSpeed();
            UpdateAll();
            ApplySelection(false);
            Application.Run();
        }
    }

    static void LoadConfig()
    {
        try
        {
            if (File.Exists(configFile))
            {
                foreach (string line in File.ReadAllLines(configFile, Encoding.UTF8))
                {
                    int i = line.IndexOf('=');
                    if (i <= 0) continue;
                    string k = line.Substring(0, i).Trim();
                    string v = line.Substring(i + 1).Trim();
                    if (k == "ethernetName" && v.Length > 0) ethName = v;
                    else if (k == "wifiName" && v.Length > 0) wifiName = v;
                    else if (k == "wifiProfile") wifiProfile = v;
                }
            }
        }
        catch { }
    }

    static void TogglePanel()
    {
        if (panel.Visible)
        {
            showTimer.Stop();
            panel.HidePanel();
            return;
        }
        int since = Environment.TickCount - panel.LastDeactivateTick;
        if (since >= 0 && since < 280) return;
        showTimer.Stop();
        showTimer.Start();
    }

    static void ExitApp()
    {
        try { if (panel != null) { panel.Hide(); panel.Dispose(); } } catch { }
        try { if (ni != null) { ni.Visible = false; ni.Dispose(); } } catch { }
        Application.Exit();
    }

    // ---------- network state ----------

    static string DetectActiveKind()
    {
        try
        {
            uint ifIndex;
            uint dest = BitConverter.ToUInt32(IPAddress.Parse("223.5.5.5").GetAddressBytes(), 0);
            if (GetBestInterface(dest, out ifIndex) == 0)
            {
                foreach (var i in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (i.OperationalStatus != OperationalStatus.Up) continue;
                    try
                    {
                        var p = i.GetIPProperties().GetIPv4Properties();
                        if (p != null && p.Index == (int)ifIndex)
                        {
                            if (i.Name == ethName) return "Ethernet";
                            if (i.Name == wifiName) return "WiFi";
                        }
                    }
                    catch { }
                }
            }
        }
        catch { }

        bool eth = false, wifi = false;
        try
        {
            foreach (var i in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (i.OperationalStatus != OperationalStatus.Up) continue;
                if (i.Name == ethName) eth = true;
                else if (i.Name == wifiName) wifi = true;
            }
        }
        catch { }
        if (eth && !wifi) return "Ethernet";
        if (wifi && !eth) return "WiFi";
        if (eth && wifi)
        {
            string st = "";
            try { if (File.Exists(stateFile)) st = File.ReadAllText(stateFile).Trim(); } catch { }
            return st == "WiFi" ? "WiFi" : "Ethernet";
        }
        return "None";
    }

    static NetworkInterface FindNic(string name)
    {
        try
        {
            foreach (var i in NetworkInterface.GetAllNetworkInterfaces())
                if (i.Name == name) return i;
        }
        catch { }
        return null;
    }

    static bool HasGateway(NetworkInterface nic)
    {
        if (nic == null) return false;
        try
        {
            foreach (var gw in nic.GetIPProperties().GatewayAddresses)
                if (gw.Address != null && gw.Address.AddressFamily == AddressFamily.InterNetwork && !gw.Address.Equals(IPAddress.Any)) return true;
        }
        catch { }
        return false;
    }

    static string FormatSpeed(long bps)
    {
        if (bps <= 0) return "";
        if (bps >= 1000000000L)
            return (bps / 1000000000.0).ToString("0.#", CultureInfo.InvariantCulture) + " Gbps";
        return (bps / 1000000.0).ToString("0.#", CultureInfo.InvariantCulture) + " Mbps";
    }

    static string AdapterSubtitle(string name, string kindName, string activeKind)
    {
        if (switchTarget == kindName) return "正在切换…";
        NetworkInterface nic = FindNic(name);
        if (nic == null) return "已关闭";
        if (nic.OperationalStatus != OperationalStatus.Up) return "未连接";
        if (!HasGateway(nic)) return "正在连接…";
        string sp = FormatSpeed(nic.Speed);
        if (sp.Length == 0) sp = "已连接";
        if (ethSelected && wifiSelected)
            return (activeKind == kindName ? "使用中 · " : "备用 · ") + sp;
        return sp;
    }

    static double SampleSpeed()
    {
        long ethR = 0, ethS = 0, wifiR = 0, wifiS = 0;
        try
        {
            foreach (var i in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (i.OperationalStatus != OperationalStatus.Up) continue;
                if (i.Name == ethName)
                {
                    var st = i.GetIPv4Statistics();
                    ethR = (long)st.BytesReceived;
                    ethS = (long)st.BytesSent;
                }
                else if (i.Name == wifiName)
                {
                    var st = i.GetIPv4Statistics();
                    wifiR = (long)st.BytesReceived;
                    wifiS = (long)st.BytesSent;
                }
            }
        }
        catch { }
        DateTime now = DateTime.Now;
        double ethD = 0, wifiD = 0, ethU = 0, wifiU = 0;
        if (lastSample != DateTime.MinValue)
        {
            double sec = (now - lastSample).TotalSeconds;
            if (sec > 0.2)
            {
                if (ethR >= lastEthRecv) ethD = (ethR - lastEthRecv) / sec;
                if (wifiR >= lastWifiRecv) wifiD = (wifiR - lastWifiRecv) / sec;
                if (ethS >= lastEthSent) ethU = (ethS - lastEthSent) / sec;
                if (wifiS >= lastWifiSent) wifiU = (wifiS - lastWifiSent) / sec;
            }
        }
        lastEthRecv = ethR;
        lastEthSent = ethS;
        lastWifiRecv = wifiR;
        lastWifiSent = wifiS;
        lastSample = now;
        long down = (long)Math.Round(ethD + wifiD);
        long up = (long)Math.Round(ethU + wifiU);
        ethDownBps = (long)Math.Round(ethD);
        wifiDownBps = (long)Math.Round(wifiD);
        speedDownBps = down;
        speedUpBps = up;
        return down / 1048576.0;
    }

    static void LoadSelection()
    {
        ethSelected = true;
        wifiSelected = true;
        try
        {
            if (File.Exists(selectionFile))
            {
                string v = File.ReadAllText(selectionFile).Trim().ToLowerInvariant();
                if (v == "eth") { ethSelected = true; wifiSelected = false; }
                else if (v == "wifi") { ethSelected = false; wifiSelected = true; }
            }
        }
        catch { }
    }

    static void SaveSelection()
    {
        string v = (ethSelected && wifiSelected) ? "both" : (ethSelected ? "eth" : "wifi");
        try { File.WriteAllText(selectionFile, v); } catch { }
    }

    static void ResetSmart()
    {
        highCount = 0;
        lowCount = 0;
        autoToWifi = false;
    }

    static void OnTileClick(bool eth)
    {
        if (switchTarget != "") return;
        if (eth && ethSelected && !wifiSelected) return;
        if (!eth && wifiSelected && !ethSelected) return;

        bool wasBoth = ethSelected && wifiSelected;
        if (wasBoth)
        {
            // both lit -> clicking one makes it exclusive
            ethSelected = eth;
            wifiSelected = !eth;
            SaveSelection();
            ResetSmart();
            LaunchSwitch(eth ? "NetSwitch_Ethernet" : "NetSwitch_WiFi", eth ? "Ethernet" : "WiFi", false);
        }
        else
        {
            // single lit -> clicking the other lights both (smart decision), the clicked adapter gets priority
            ethSelected = true;
            wifiSelected = true;
            highCount = 0;
            lowCount = 0;
            autoToWifi = !eth && smartEnabled;
            SaveSelection();
            LaunchSwitch(eth ? "NetSwitch_Ethernet" : "NetSwitch_WiFi", eth ? "Ethernet" : "WiFi", false);
        }
    }

    static void ApplySelection(bool announce)
    {
        if (switchTarget != "") return;
        bool useEth = !wifiSelected || ethSelected;
        LaunchSwitch(useEth ? "NetSwitch_Ethernet" : "NetSwitch_WiFi", useEth ? "Ethernet" : "WiFi", announce);
    }

    static void ToggleSmart()
    {
        smartEnabled = !smartEnabled;
        try { File.WriteAllText(smartFile, smartEnabled ? "1" : "0"); } catch { }
        highCount = 0;
        lowCount = 0;
        if (!smartEnabled) autoToWifi = false;
        UpdateAll();
    }

    static void OnTick()
    {
        double speed = SampleSpeed();
        string kind = DetectActiveKind();
        bool both = ethSelected && wifiSelected;

        if (DateTime.Now >= busyUntil && both && smartEnabled && (kind == "Ethernet" || kind == "WiFi"))
        {
            if (kind == "Ethernet")
            {
                if (DateTime.Now >= smartCooldownUntil)
                {
                    double ethSpeedMBps = ethDownBps / 1048576.0;
                    if (ethSpeedMBps >= START_MBPS) highCount++; else highCount = 0;
                    if (highCount >= START_TICKS)
                    {
                        highCount = 0;
                        autoToWifi = true;
                        lowCount = 0;
                        LaunchSwitch("NetSwitch_WiFi", "WiFi", true);
                    }
                }
            }
            else if (kind == "WiFi" && autoToWifi)
            {
                if (speed < STOP_MBPS) lowCount++; else lowCount = 0;
                if (lowCount >= STOP_TICKS && (DateTime.Now - lastSwitchTime).TotalSeconds > 20)
                {
                    lowCount = 0;
                    autoToWifi = false;
                    LaunchSwitch("NetSwitch_Ethernet", "Ethernet", true);
                }
            }
        }
        UpdateAll();
    }

    static void LaunchSwitch(string taskName, string targetKind, bool announce)
    {
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe", "/run /tn \"" + taskName + "\"");
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            psi.CreateNoWindow = true;
            psi.UseShellExecute = false;
            Process.Start(psi);

            switchTarget = targetKind;
            switchRequestedAt = DateTime.Now;
            switchDeadline = DateTime.Now.AddSeconds(8);
            busyUntil = DateTime.Now.AddSeconds(5);
            lastSwitchTime = DateTime.Now;
            if (targetKind == "Ethernet")
            {
                autoToWifi = false;
                if (announce) smartCooldownUntil = DateTime.Now.AddSeconds(60);
            }
            if (mainTimer != null && mainTimer.Interval != 150) mainTimer.Interval = 150;
            if (announce)
                ni.ShowBalloonTip(1500, "智能切换", targetKind == "WiFi" ? "检测到高速下载，正在切到 WiFi…" : "下载已结束，正在切回以太网…", ToolTipIcon.Info);
            UpdateAll();
        }
        catch (Exception ex)
        {
            switchTarget = "";
            if (mainTimer != null) mainTimer.Interval = 1000;
            ni.ShowBalloonTip(2500, "网络切换", "执行失败：" + ex.Message, ToolTipIcon.Error);
        }
    }

    static void UpdateAll()
    {
        string st = "";
        try { if (File.Exists(stateFile)) st = File.ReadAllText(stateFile).Trim(); } catch { }
        string active = DetectActiveKind();

        if (switchTarget != "")
        {
            bool done = active == switchTarget && (DateTime.Now - switchRequestedAt).TotalMilliseconds > 150;
            if (done || st.StartsWith("Error:") || DateTime.Now > switchDeadline)
            {
                switchTarget = "";
                if (mainTimer != null && mainTimer.Interval != 1000) mainTimer.Interval = 1000;
            }
        }

        if (st.StartsWith("Error:"))
        {
            if (st != lastErrorShown)
            {
                lastErrorShown = st;
                ni.ShowBalloonTip(4500, "切换失败", st.Substring(6).Trim(), ToolTipIcon.Warning);
            }
        }
        else if (st == "WiFi" || st == "Ethernet")
        {
            lastErrorShown = "";
        }

        string label;
        if (active == "Ethernet") { label = "以太网"; ni.Icon = ethIcon; }
        else if (active == "WiFi") { label = "WiFi"; ni.Icon = wifiIcon; }
        else { label = "未连接"; ni.Icon = noneIcon; }
        string tip = "当前：" + label + " | 智能:" + (smartEnabled ? "开" : "关");
        if (tip.Length > 63) tip = tip.Substring(0, 63);
        if (ni.Text != tip) ni.Text = tip;

        panel.SetState(active, switchTarget, AdapterSubtitle(ethName, "Ethernet", active), AdapterSubtitle(wifiName, "WiFi", active),
            ethSelected, wifiSelected, smartEnabled, speedDownBps, speedUpBps);
    }

    // ---------- tray icons ----------

    static GraphicsPath RoundRect(Rectangle r, int radius)
    {
        int d = radius * 2;
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    static Icon IconFromBitmap(Bitmap bmp)
    {
        IntPtr h = bmp.GetHicon();
        try
        {
            using (var tmp = Icon.FromHandle(h))
                return (Icon)tmp.Clone();
        }
        finally
        {
            DestroyIcon(h);
            bmp.Dispose();
        }
    }

    static Icon MakeWifiIcon()
    {
        var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using (var path = RoundRect(new Rectangle(1, 1, 30, 30), 7))
            using (var bg = new SolidBrush(Color.FromArgb(0, 120, 212)))
                g.FillPath(bg, path);
            using (var pen = new Pen(Color.White, 2.6f))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                g.DrawArc(pen, 7, 8, 18, 18, 220, 100);
                g.DrawArc(pen, 11, 12, 10, 10, 220, 100);
                using (var b = new SolidBrush(Color.White)) g.FillEllipse(b, 14, 20, 4, 4);
            }
        }
        return IconFromBitmap(bmp);
    }

    static Icon MakeEthIcon()
    {
        var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using (var path = RoundRect(new Rectangle(1, 1, 30, 30), 7))
            using (var bg = new SolidBrush(Color.FromArgb(16, 137, 62)))
                g.FillPath(bg, path);
            using (var pen = new Pen(Color.White, 2.2f))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                g.DrawRectangle(pen, 7, 8, 18, 12);
                g.DrawLine(pen, 16, 20, 16, 24);
                g.DrawLine(pen, 11, 24, 21, 24);
            }
        }
        return IconFromBitmap(bmp);
    }

    static Icon MakeNoneIcon()
    {
        var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using (var path = RoundRect(new Rectangle(1, 1, 30, 30), 7))
            using (var bg = new SolidBrush(Color.FromArgb(120, 120, 120)))
                g.FillPath(bg, path);
            using (var pen = new Pen(Color.White, 2.6f))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                g.DrawLine(pen, 10, 10, 22, 22);
                g.DrawLine(pen, 22, 10, 10, 22);
            }
        }
        return IconFromBitmap(bmp);
    }
}

// ================= Win11-style flyout panel =================

class NetPanel : Form
{
    public event Action EthClicked;
    public event Action WifiClicked;
    public event Action SmartClicked;
    public event Action LogClicked;
    public event Action ExitClicked;

    public int LastDeactivateTick;

    const float LW = 360f;
    const float LH = 330f;
    const float LPAD = 20f;
    const int OPEN_MS = 260;

    float S = 1f;
    string activeKind = "None";
    string switchingTarget = "";
    string ethSub = "";
    string wifiSub = "";
    bool ethLit = true;
    bool wifiLit = true;
    bool smartOn = true;
    long downBps = 0;
    long upBps = 0;
    string hover = null;

    RectangleF rEth, rWifi, rSpeed, rSmart, rLog, rExit;
    float div1Y;

    System.Windows.Forms.Timer animTimer;
    Stopwatch animWatch = new Stopwatch();
    int animFromY, animToY;
    double animFromOp = 1.0, animToOp = 1.0;
    int animDuration = OPEN_MS;

    // theme
    Color cBg, cBorder, cDivider, cText, cSub, cTileBg, cTileHover, cTileBorder, cHover, cAccent, cAccentHover, cOnAccent, cSwitchOff, cSwitchOffThumb, cThumbOn;

    Font fTitle, fTile, fTileSub, fRow, fRowSub, fFooter, fSpeed, fBadge;

    public NetPanel()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        DoubleBuffered = true;
        KeyPreview = true;
        AutoScaleMode = AutoScaleMode.None;
        Font = new Font("Microsoft YaHei UI", 9F);
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);

        fTitle = new Font("Microsoft YaHei UI", 13F, FontStyle.Bold);
        fTile = new Font("Microsoft YaHei UI", 10.5F, FontStyle.Bold);
        fTileSub = new Font("Microsoft YaHei UI", 8.5F);
        fRow = new Font("Microsoft YaHei UI", 9.75F);
        fRowSub = new Font("Microsoft YaHei UI", 8.5F);
        fFooter = new Font("Microsoft YaHei UI", 9F);
        fSpeed = new Font("Microsoft YaHei UI", 12.5F, FontStyle.Bold);
        fBadge = new Font("Microsoft YaHei UI", 9F, FontStyle.Bold);

        animTimer = new System.Windows.Forms.Timer();
        animTimer.Interval = 10;
        animTimer.Tick += delegate { OnAnimTick(); };

        using (Graphics g = CreateGraphics())
            S = g.DpiX / 96f;

        LoadTheme();
        Recalc();
    }

    public void SetState(string activeKind, string switchingTarget, string ethSub, string wifiSub, bool ethLit, bool wifiLit, bool smartOn, long downBps, long upBps)
    {
        this.activeKind = activeKind;
        this.switchingTarget = switchingTarget;
        this.ethSub = ethSub;
        this.wifiSub = wifiSub;
        this.ethLit = ethLit;
        this.wifiLit = wifiLit;
        this.smartOn = smartOn;
        this.downBps = downBps;
        this.upBps = upBps;
        if (Visible) Invalidate();
    }

    void StopAnim()
    {
        if (animTimer != null) animTimer.Stop();
    }

    // Instant, flicker-free retract.
    public void HidePanel()
    {
        StopAnim();
        if (Visible) Hide();
        Opacity = 1.0;
        LastDeactivateTick = Environment.TickCount;
    }

    void OnAnimTick()
    {
        double t = animWatch.Elapsed.TotalMilliseconds / animDuration;
        if (t >= 1.0)
        {
            animTimer.Stop();
            Opacity = 1.0;
            Location = new Point(Left, animToY);
            return;
        }
        // Fluent-like: quick start, long gentle settle; fade catches up faster than the slide
        double ease = 1.0 - Math.Pow(1.0 - t, 3.2);
        int ny = animFromY + (int)Math.Round((animToY - animFromY) * ease);
        double fade = t / 0.65;
        if (fade > 1.0) fade = 1.0;
        double op2 = animFromOp + (animToOp - animFromOp) * fade;
        if (op2 < 0.01) op2 = 0.01;
        Location = new Point(Left, ny);
        Opacity = op2;
    }

    // Open from the clicked tray icon: align horizontally with the icon and glide up + fade in.
    public void ShowAnchored(Point clickScreen)
    {
        LoadTheme();
        StopAnim();
        Rectangle wa = Screen.FromPoint(clickScreen).WorkingArea;
        int w = Width, h = Height;
        int x = clickScreen.X - w + (int)Math.Round(26 * S);
        int minX = wa.Left + (int)Math.Round(8 * S);
        int maxX = wa.Right - w - (int)Math.Round(8 * S);
        if (x < minX) x = minX;
        if (x > maxX) x = maxX;

        int finalY = wa.Bottom - h - (int)Math.Round(8 * S);
        animFromY = finalY + (int)Math.Round(22 * S);
        animToY = finalY;
        animFromOp = 0.01;
        animToOp = 1.0;
        animDuration = OPEN_MS;

        Location = new Point(x, animFromY);
        Opacity = 0.01;
        if (!Visible) Show();
        BringToFront();
        Activate();
        animWatch.Restart();
        animTimer.Start();
        Invalidate();
    }

    void LoadTheme()
    {
        bool light = true;
        try
        {
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
            {
                if (k != null)
                {
                    object v = k.GetValue("SystemUsesLightTheme");
                    if (v == null) v = k.GetValue("AppsUseLightTheme");
                    if (v != null) light = Convert.ToInt32(v) != 0;
                }
            }
        }
        catch { }

        if (light)
        {
            cBg = Color.FromArgb(243, 243, 243);
            cBorder = Color.FromArgb(222, 222, 222);
            cDivider = Color.FromArgb(226, 226, 226);
            cText = Color.FromArgb(26, 26, 26);
            cSub = Color.FromArgb(96, 96, 96);
            cTileBg = Color.FromArgb(255, 255, 255);
            cTileHover = Color.FromArgb(248, 248, 248);
            cTileBorder = Color.FromArgb(222, 222, 222);
            cHover = Color.FromArgb(232, 232, 232);
            cAccent = Color.FromArgb(0, 103, 192);
            cAccentHover = Color.FromArgb(25, 118, 200);
            cOnAccent = Color.FromArgb(255, 255, 255);
            cSwitchOff = Color.FromArgb(138, 138, 138);
            cSwitchOffThumb = Color.FromArgb(95, 95, 95);
            cThumbOn = Color.FromArgb(255, 255, 255);
        }
        else
        {
            cBg = Color.FromArgb(32, 32, 32);
            cBorder = Color.FromArgb(58, 58, 58);
            cDivider = Color.FromArgb(56, 56, 56);
            cText = Color.FromArgb(255, 255, 255);
            cSub = Color.FromArgb(176, 176, 176);
            cTileBg = Color.FromArgb(45, 45, 45);
            cTileHover = Color.FromArgb(53, 53, 53);
            cTileBorder = Color.FromArgb(64, 64, 64);
            cHover = Color.FromArgb(50, 50, 50);
            cAccent = Color.FromArgb(76, 194, 255);
            cAccentHover = Color.FromArgb(105, 204, 255);
            cOnAccent = Color.FromArgb(0, 32, 54);
            cSwitchOff = Color.FromArgb(170, 170, 170);
            cSwitchOffThumb = Color.FromArgb(180, 180, 180);
            cThumbOn = Color.FromArgb(0, 32, 54);
        }
        BackColor = cBg;
    }

    static GraphicsPath RoundRectPath(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        float d = radius * 2f;
        if (d > r.Width) d = r.Width;
        if (d > r.Height) d = r.Height;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    void UpdateRegion()
    {
        float bodyH = (float)Math.Round(LH * S);
        Region old = Region;
        using (var gp = RoundRectPath(new RectangleF(0, 0, Width, bodyH), 9f * S))
            Region = new Region(gp);
        if (old != null) old.Dispose();
    }

    void Recalc()
    {
        float s = S;
        float W = LW * s;
        float bodyH = (float)Math.Round(LH * s);
        ClientSize = new Size((int)Math.Round(W), (int)Math.Round(bodyH));

        float pad = LPAD * s;
        float tileW = 155f * s;
        float tileH = 86f * s;
        float tileY = 50f * s;
        float gap = 10f * s;
        rEth = new RectangleF(pad, tileY, tileW, tileH);
        rWifi = new RectangleF(pad + tileW + gap, tileY, tileW, tileH);
        rSpeed = new RectangleF(pad, 146f * s, W - 2f * pad, 62f * s);
        rSmart = new RectangleF(12f * s, 218f * s, W - 24f * s, 54f * s);
        div1Y = 279f * s;

        Size logSz = TextRenderer.MeasureText("查看日志", fFooter);
        Size exitSz = TextRenderer.MeasureText("退出", fFooter);
        float footerY = 287f * s;
        float btnH = 33f * s;
        float exitW = exitSz.Width + 22f * s;
        float logW = logSz.Width + 22f * s;
        rExit = new RectangleF(W - pad - exitW + 10f * s, footerY, exitW, btnH);
        rLog = new RectangleF(rExit.X - 2f * s - logW, footerY, logW, btnH);

        UpdateRegion();
    }

    // ---------- painting ----------

    void DrawStr(Graphics g, string text, Font f, Color c, float x, float y)
    {
        TextRenderer.DrawText(g, text, f, new Point((int)Math.Round(x), (int)Math.Round(y)), c,
            TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
    }

    static void DrawEthGlyph(Graphics g, float x, float y, float size, Color c)
    {
        float u = size / 24f;
        using (var pen = new Pen(c, 1.8f * u))
        {
            pen.StartCap = LineCap.Round;
            pen.EndCap = LineCap.Round;
            pen.LineJoin = LineJoin.Round;
            using (var body = RoundRectPath(new RectangleF(x + 2.5f * u, y + 3f * u, 19f * u, 13f * u), 2.4f * u))
                g.DrawPath(pen, body);
            g.DrawLine(pen, x + 12f * u, y + 16f * u, x + 12f * u, y + 20.5f * u);
            g.DrawLine(pen, x + 8f * u, y + 20.5f * u, x + 16f * u, y + 20.5f * u);
        }
    }

    static void DrawWifiGlyph(Graphics g, float x, float y, float size, Color c)
    {
        float u = size / 24f;
        using (var pen = new Pen(c, 1.8f * u))
        {
            pen.StartCap = LineCap.Round;
            pen.EndCap = LineCap.Round;
            g.DrawArc(pen, x + 2f * u, y + 4f * u, 20f * u, 20f * u, 225, 90);
            g.DrawArc(pen, x + 6f * u, y + 8.5f * u, 12f * u, 12f * u, 225, 90);
            using (var b = new SolidBrush(c))
                g.FillEllipse(b, x + 10.2f * u, y + 16.4f * u, 3.6f * u, 3.6f * u);
        }
    }

    static string FormatRate(long bps)
    {
        if (bps < 0) bps = 0;
        if (bps < 1024)
        {
            double kb = bps / 1024.0;
            if (kb < 0.05) return "0 KB/s";
            return kb.ToString("0.0", CultureInfo.InvariantCulture) + " KB/s";
        }
        if (bps < 1048576)
        {
            double kb = bps / 1024.0;
            return kb.ToString(kb < 100 ? "0.#" : "0", CultureInfo.InvariantCulture) + " KB/s";
        }
        if (bps < 1073741824L)
        {
            double mb = bps / 1048576.0;
            return mb.ToString(mb < 100 ? "0.#" : "0", CultureInfo.InvariantCulture) + " MB/s";
        }
        double gb = bps / 1073741824.0;
        return gb.ToString("0.00", CultureInfo.InvariantCulture) + " GB/s";
    }

    static void DrawArrowGlyph(Graphics g, float x, float y, float size, bool down, Color c)
    {
        float u = size / 16f;
        using (var pen = new Pen(c, 1.9f * u))
        {
            pen.StartCap = LineCap.Round;
            pen.EndCap = LineCap.Round;
            pen.LineJoin = LineJoin.Round;
            if (down)
            {
                g.DrawLine(pen, x + 8f * u, y + 2f * u, x + 8f * u, y + 14f * u);
                g.DrawLines(pen, new PointF[] {
                    new PointF(x + 3.5f * u, y + 9.5f * u),
                    new PointF(x + 8f * u, y + 14f * u),
                    new PointF(x + 12.5f * u, y + 9.5f * u)
                });
            }
            else
            {
                g.DrawLine(pen, x + 8f * u, y + 14f * u, x + 8f * u, y + 2f * u);
                g.DrawLines(pen, new PointF[] {
                    new PointF(x + 3.5f * u, y + 6.5f * u),
                    new PointF(x + 8f * u, y + 2f * u),
                    new PointF(x + 12.5f * u, y + 6.5f * u)
                });
            }
        }
    }

    void DrawSpeedCard(Graphics g, RectangleF r)
    {
        using (var path = RoundRectPath(r, 8f * S))
        {
            using (var b = new SolidBrush(cTileBg)) g.FillPath(b, path);
            using (var p = new Pen(cTileBorder, 1f * S)) g.DrawPath(p, path);
        }
        float midX = r.X + r.Width / 2f;
        using (var p = new Pen(cDivider, 1f * S))
            g.DrawLine(p, midX, r.Y + 14f * S, midX, r.Bottom - 14f * S);
        DrawSpeedHalf(g, r.X, r.Y, r.Width / 2f, true, downBps);
        DrawSpeedHalf(g, midX, r.Y, r.Width / 2f, false, upBps);
    }

    void DrawSpeedHalf(Graphics g, float x, float y, float w, bool down, long bps)
    {
        float ix = x + 16f * S;
        DrawArrowGlyph(g, ix, y + 12f * S, 15f * S, down, cAccent);
        DrawStr(g, down ? "下载" : "上传", fTileSub, cSub, ix + 23f * S, y + 12f * S);
        DrawStr(g, FormatRate(bps), fSpeed, cText, ix, y + 31f * S);
    }

    void DrawTile(Graphics g, RectangleF r, string key, string title, string sub, bool selected, bool isTarget)
    {
        bool clickable = switchingTarget == "";
        Color fill;
        if (selected) fill = (clickable && hover == key) ? cAccentHover : cAccent;
        else if (clickable && hover == key) fill = cTileHover;
        else fill = cTileBg;

        using (var path = RoundRectPath(r, 8f * S))
        {
            using (var b = new SolidBrush(fill)) g.FillPath(b, path);
            if (!selected)
            {
                using (var p = new Pen(isTarget ? cAccent : cTileBorder, 1f * S))
                    g.DrawPath(p, path);
            }
        }

        Color fg = selected ? cOnAccent : cText;
        Color fgSub = selected ? cOnAccent : cSub;

        float ix = r.X + 14f * S;
        float iy = r.Y + 13f * S;
        if (key == "eth") DrawEthGlyph(g, ix, iy, 22f * S, fg);
        else DrawWifiGlyph(g, ix, iy, 22f * S, fg);

        DrawStr(g, title, fTile, fg, r.X + 14f * S, r.Y + 42f * S);
        DrawStr(g, sub, fTileSub, fgSub, r.X + 14f * S, r.Y + 63f * S);
    }

    void DrawSwitch(Graphics g, float x, float y, bool on)
    {
        float w = 40f * S;
        float h = 20f * S;
        float rad = h / 2f;
        RectangleF track = new RectangleF(x, y, w, h);
        using (var path = RoundRectPath(track, rad))
        {
            if (on)
            {
                using (var b = new SolidBrush(cAccent)) g.FillPath(b, path);
                using (var p = new Pen(cAccent, 1.5f * S)) g.DrawPath(p, path);
            }
            else
            {
                using (var p = new Pen(cSwitchOff, 1.5f * S)) g.DrawPath(p, path);
            }
        }
        float d = 12f * S;
        float cx = on ? (x + w - rad) : (x + rad);
        float cy = y + h / 2f;
        using (var b = new SolidBrush(on ? cThumbOn : cSwitchOffThumb))
            g.FillEllipse(b, cx - d / 2f, cy - d / 2f, d, d);
    }

    void DrawToggleRow(Graphics g, RectangleF r, string key, string title, string sub, bool on, bool busy)
    {
        bool clickable = !busy;
        if (clickable && hover == key)
        {
            using (var path = RoundRectPath(r, 6f * S))
            using (var b = new SolidBrush(cHover))
                g.FillPath(b, path);
        }
        float tx = r.X + (LPAD - 12f) * S;
        DrawStr(g, title, fRow, cText, tx, r.Y + 8f * S);
        DrawStr(g, sub, fRowSub, cSub, tx, r.Y + 28f * S);

        float sw = 40f * S;
        float sh = 20f * S;
        float sx = r.Right - 8f * S - sw;
        float sy = r.Y + (r.Height - sh) / 2f;
        DrawSwitch(g, sx, sy, on);
    }

    void DrawDivider(Graphics g, float y)
    {
        using (var p = new Pen(cDivider, 1f * S))
            g.DrawLine(p, LPAD * S, y, Width - LPAD * S, y);
    }

    void DrawFooter(Graphics g)
    {
        DrawFooterButton(g, rLog, "查看日志", hover == "log");
        DrawFooterButton(g, rExit, "退出", hover == "exit");
    }

    void DrawFooterButton(Graphics g, RectangleF r, string text, bool hov)
    {
        if (hov)
        {
            using (var path = RoundRectPath(r, 6f * S))
            using (var b = new SolidBrush(cHover))
                g.FillPath(b, path);
        }
        TextRenderer.DrawText(g, text, fFooter,
            new Rectangle((int)Math.Round(r.X), (int)Math.Round(r.Y), (int)Math.Round(r.Width), (int)Math.Round(r.Height)),
            hov ? cText : cSub,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        using (var b = new SolidBrush(cBg)) g.FillRectangle(b, ClientRectangle);

        DrawStr(g, "网络", fTitle, cText, LPAD * S, 12f * S);
        if (ethLit && wifiLit)
        {
            TextRenderer.DrawText(g, "智能决策", fBadge,
                new Rectangle((int)(Width / 2f), (int)Math.Round(12 * S), (int)(Width / 2f - (LPAD - 4) * S), (int)Math.Round(26 * S)),
                cAccent,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
        }

        DrawTile(g, rEth, "eth", "以太网", ethSub, ethLit, switchingTarget == "Ethernet");
        DrawTile(g, rWifi, "wifi", "WiFi", wifiSub, wifiLit, switchingTarget == "WiFi");
        DrawSpeedCard(g, rSpeed);

        DrawToggleRow(g, rSmart, "smart", "智能模式", "高速下载时自动切换到 WiFi", smartOn, false);
        DrawDivider(g, div1Y);
        DrawFooter(g);

        using (var path = RoundRectPath(new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f), 9f * S))
        using (var p = new Pen(cBorder, 1f * S))
            g.DrawPath(p, path);
    }

    // ---------- interaction ----------

    string HitTest(Point p)
    {
        PointF pf = p;
        if (switchingTarget == "")
        {
            if (rEth.Contains(pf)) return "eth";
            if (rWifi.Contains(pf)) return "wifi";
        }
        if (rSmart.Contains(pf)) return "smart";
        if (rLog.Contains(pf)) return "log";
        if (rExit.Contains(pf)) return "exit";
        return null;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        string h = HitTest(e.Location);
        if (h != hover) { hover = h; Invalidate(); }
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        if (hover != null) { hover = null; Invalidate(); }
        base.OnMouseLeave(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        string h = HitTest(e.Location);
        if (h == "eth") { Action a = EthClicked; if (a != null) a(); }
        else if (h == "wifi") { Action a = WifiClicked; if (a != null) a(); }
        else if (h == "smart") { Action a = SmartClicked; if (a != null) a(); }
        else if (h == "log") { Action a = LogClicked; if (a != null) a(); }
        else if (h == "exit") { Action a = ExitClicked; if (a != null) a(); }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape)
        {
            HidePanel();
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        if (!Disposing && Visible)
            HidePanel();
    }
}

class TrayWatcher : NativeWindow
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern uint RegisterWindowMessage(string lpString);
    static readonly uint TaskbarCreatedMsg = RegisterWindowMessage("TaskbarCreated");
    public event Action TaskbarRestarted;

    public TrayWatcher()
    {
        CreateHandle(new CreateParams());
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (TaskbarCreatedMsg != 0 && m.Msg == (int)TaskbarCreatedMsg)
        {
            Action a = TaskbarRestarted;
            if (a != null) a();
        }
    }
}
