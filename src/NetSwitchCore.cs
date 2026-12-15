using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;

class NetSwitchCore
{
    static string baseDir;
    static string logFile;
    static string stateFile;
    static string ethName = "Ethernet";
    static string wifiName = "WiFi";
    static string wifiProfile = "";
    const int FAST_METRIC = 5;
    const int SLOW_METRIC = 50;

    static void Log(string msg)
    {
        try
        {
            File.AppendAllText(logFile, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " [" + Process.GetCurrentProcess().Id + "] " + msg + "\r\n", new UTF8Encoding(false));
        }
        catch { }
    }

    static void SetState(string s)
    {
        try { File.WriteAllText(stateFile, s, new UTF8Encoding(false)); } catch { }
    }

    static void LoadConfig()
    {
        try
        {
            string p = Path.Combine(baseDir, "config.ini");
            if (File.Exists(p))
            {
                foreach (string line in File.ReadAllLines(p, Encoding.UTF8))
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

    static NetworkInterface GetNic(string name)
    {
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                if (ni.Name == name) return ni;
        }
        catch { }
        return null;
    }

    static bool IsUp(NetworkInterface ni)
    {
        return ni != null && ni.OperationalStatus == OperationalStatus.Up;
    }

    static bool HasIPv4Gateway(NetworkInterface ni)
    {
        if (ni == null) return false;
        try
        {
            foreach (var gw in ni.GetIPProperties().GatewayAddresses)
                if (gw.Address != null && gw.Address.AddressFamily == AddressFamily.InterNetwork && !gw.Address.Equals(IPAddress.Any)) return true;
        }
        catch { }
        return false;
    }

    static string GetIPv4(NetworkInterface ni)
    {
        if (ni == null) return null;
        try
        {
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                if (ua.Address != null && ua.Address.AddressFamily == AddressFamily.InterNetwork && !ua.Address.Equals(IPAddress.Any)) return ua.Address.ToString();
        }
        catch { }
        return null;
    }

    static string GetGateway(NetworkInterface ni)
    {
        if (ni == null) return null;
        try
        {
            foreach (var gw in ni.GetIPProperties().GatewayAddresses)
                if (gw.Address != null && gw.Address.AddressFamily == AddressFamily.InterNetwork && !gw.Address.Equals(IPAddress.Any)) return gw.Address.ToString();
        }
        catch { }
        return null;
    }

    static int RunNetshCode(string args, int timeoutMs, out string output)
    {
        output = "";
        try
        {
            var psi = new ProcessStartInfo("netsh.exe", args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            using (var p = Process.Start(psi))
            {
                string o = p.StandardOutput.ReadToEnd();
                string e = p.StandardError.ReadToEnd();
                if (!p.WaitForExit(timeoutMs))
                {
                    try { p.Kill(); } catch { }
                    return -2;
                }
                output = (o + " " + e).Replace("\r", " ").Replace("\n", " ").Trim();
                return p.ExitCode;
            }
        }
        catch (Exception ex) { output = ex.Message; return -1; }
    }

    static string RunNetsh(string args, int timeoutMs)
    {
        string outp;
        RunNetshCode(args, timeoutMs, out outp);
        return outp;
    }

    // Fire all four metric changes in parallel: cuts switch latency from ~4 process spawns to ~1.
    static void SetMetricPair(string fastAlias, string slowAlias)
    {
        string[] cmds = new string[]
        {
            "interface ipv4 set interface \"" + fastAlias + "\" metric=" + FAST_METRIC,
            "interface ipv6 set interface \"" + fastAlias + "\" metric=" + FAST_METRIC,
            "interface ipv4 set interface \"" + slowAlias + "\" metric=" + SLOW_METRIC,
            "interface ipv6 set interface \"" + slowAlias + "\" metric=" + SLOW_METRIC
        };
        var procs = new List<Process>();
        try
        {
            foreach (string arg in cmds)
            {
                var psi = new ProcessStartInfo("netsh.exe", arg);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                try { procs.Add(Process.Start(psi)); } catch { }
            }
            var sw = Stopwatch.StartNew();
            foreach (var p in procs)
            {
                int left = (int)Math.Max(0, 4000 - sw.ElapsedMilliseconds);
                try
                {
                    if (!p.WaitForExit(left))
                    {
                        try { p.Kill(); } catch { }
                    }
                }
                catch { }
            }
        }
        catch { }
        finally
        {
            foreach (var p in procs) { try { p.Dispose(); } catch { } }
        }
    }

    static void EnableAdapter(string alias, string label)
    {
        Log("Enabling " + label + " (" + alias + ")");
        string outp;
        int code = RunNetshCode("interface set interface name=\"" + alias + "\" admin=enable", 5000, out outp);
        Log("netsh enable " + label + ": code=" + code + " " + outp);
        Thread.Sleep(300);
    }

    static bool WaitReady(string alias, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            var ni = GetNic(alias);
            if (IsUp(ni) && HasIPv4Gateway(ni)) return true;
            Thread.Sleep(120);
        }
        return false;
    }

    static string GetActiveKind()
    {
        try
        {
            var eth = GetNic(ethName);
            var wifi = GetNic(wifiName);
            var map = new Dictionary<string, string>();
            if (IsUp(eth)) foreach (var ua in eth.GetIPProperties().UnicastAddresses)
                if (ua.Address.AddressFamily == AddressFamily.InterNetwork) map[ua.Address.ToString()] = "Ethernet";
            if (IsUp(wifi)) foreach (var ua in wifi.GetIPProperties().UnicastAddresses)
                if (ua.Address.AddressFamily == AddressFamily.InterNetwork) map[ua.Address.ToString()] = "WiFi";

            var psi = new ProcessStartInfo("route.exe", "print -4");
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            int bestMetric = int.MaxValue;
            string best = null;
            using (var p = Process.Start(psi))
            {
                string text = p.StandardOutput.ReadToEnd();
                p.WaitForExit(3000);
                foreach (string raw in text.Split('\n'))
                {
                    string line = raw.Trim();
                    if (!line.StartsWith("0.0.0.0")) continue;
                    string[] parts = line.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 5) continue;
                    if (parts[1] != "0.0.0.0") continue;
                    string ifaceIp = parts[3];
                    int metric;
                    if (!int.TryParse(parts[4], out metric)) continue;
                    string kind;
                    if (map.TryGetValue(ifaceIp, out kind) && metric < bestMetric) { bestMetric = metric; best = kind; }
                }
            }
            if (best != null) return best;
            if (IsUp(eth)) return "Ethernet";
            if (IsUp(wifi)) return "WiFi";
        }
        catch { }
        return "None";
    }

    static void EnsureWiFi()
    {
        var wifi = GetNic(wifiName);
        if (wifi != null && IsUp(wifi) && HasIPv4Gateway(wifi)) return;

        EnableAdapter(wifiName, "WiFi");

        var firstWait = Stopwatch.StartNew();
        while (firstWait.ElapsedMilliseconds < 1500)
        {
            wifi = GetNic(wifiName);
            if (wifi != null && IsUp(wifi) && HasIPv4Gateway(wifi)) return;
            Thread.Sleep(120);
        }

        wifi = GetNic(wifiName);
        if (wifi == null) throw new Exception("未找到 WiFi 网卡：" + wifiName);
        if (string.IsNullOrEmpty(wifiProfile)) throw new Exception("config.ini 未配置 wifiProfile");

        Log("Connecting WiFi profile: " + wifiProfile);
        string outp = RunNetsh("wlan connect name=\"" + wifiProfile + "\" ssid=\"" + wifiProfile + "\" interface=\"" + wifiName + "\"", 8000);
        Log("netsh wlan connect: " + outp);
        if (!WaitReady(wifiName, 20000)) throw new Exception("WiFi 连接失败，已保持当前网络");
    }

    static void EnsureEthernet()
    {
        var eth = GetNic(ethName);
        if (eth != null && IsUp(eth) && HasIPv4Gateway(eth)) return;

        EnableAdapter(ethName, "Ethernet");
        if (!WaitReady(ethName, 10000)) throw new Exception("以太网未插网线或未连通，已保持当前网络");
    }

    static void SwitchToWiFi()
    {
        var sw = Stopwatch.StartNew();
        Log("Switch -> WiFi requested");
        EnsureWiFi();
        SetMetricPair(wifiName, ethName);
        SetState("WiFi");
        Log("Switch -> WiFi OK (" + sw.ElapsedMilliseconds + " ms)");
    }

    static void SwitchToEthernet()
    {
        var sw = Stopwatch.StartNew();
        Log("Switch -> Ethernet requested");
        EnsureEthernet();
        SetMetricPair(ethName, wifiName);
        SetState("Ethernet");
        Log("Switch -> Ethernet OK (" + sw.ElapsedMilliseconds + " ms)");
    }

    static int Main(string[] args)
    {
        try
        {
            baseDir = Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location);
            logFile = Path.Combine(baseDir, "NetSwitch.log");
            stateFile = Path.Combine(baseDir, "state.txt");
            LoadConfig();
            string target = "Toggle";
            for (int i = 0; i < args.Length; i++)
            {
                if ((args[i] == "-Target" || args[i] == "/Target") && i + 1 < args.Length) target = args[i + 1];
                else if (args[i] == "WiFi" || args[i] == "Ethernet" || args[i] == "Toggle") target = args[i];
            }
            if (target == "Toggle")
            {
                string cur = GetActiveKind();
                Log("Toggle requested, current=" + cur);
                if (cur == "Ethernet") target = "WiFi";
                else if (cur == "WiFi") target = "Ethernet";
                else
                {
                    var eth = GetNic(ethName);
                    target = (IsUp(eth) && HasIPv4Gateway(eth)) ? "WiFi" : "Ethernet";
                }
                Log("Toggle decided target=" + target);
            }
            if (target == "WiFi") SwitchToWiFi();
            else SwitchToEthernet();
            return 0;
        }
        catch (Exception ex)
        {
            Log("ERROR: " + ex.Message);
            SetState("Error: " + ex.Message);
            return 1;
        }
    }
}
