using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using WinForms = System.Windows.Forms;

namespace DmoDiag;

internal static class Program
{
    static readonly StringBuilder R = new();
    static string OutDir = Environment.CurrentDirectory;

    [STAThread]
    static int Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }

        string cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "help";
        var opt = ParseOpts(args);

        string outArg = Get(opt, "out");
        if (!string.IsNullOrWhiteSpace(outArg)) { Directory.CreateDirectory(outArg); OutDir = outArg; }

        try
        {
            switch (cmd)
            {
                case "list":      return CmdList();
                case "probe":     return CmdProbe(opt);
                case "sendinput": return CmdSendInput(opt);
                case "capture":   return CmdCapture(opt);
                case "full":      return CmdFull(opt);
                default:          return Help();
            }
        }
        catch (Exception ex)
        {
            Say("EXCEPTION: " + ex.GetType().Name + " - " + ex.Message, "ERR");
            Say(ex.StackTrace ?? "", "ERR");
            return 9;
        }
        finally { Flush(); }
    }

    static Dictionary<string, string> ParseOpts(string[] a)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < a.Length; i++)
        {
            if (a[i].StartsWith("-"))
            {
                string k = a[i].TrimStart('-');
                string v = (i + 1 < a.Length && !a[i + 1].StartsWith("-")) ? a[++i] : "1";
                d[k] = v;
            }
        }
        return d;
    }

    static string Get(Dictionary<string, string> o, string k, string def = null)
        => o.TryGetValue(k, out var v) ? v : def;

    static int GetInt(Dictionary<string, string> o, string k, int def)
        => int.TryParse(Get(o, k), out var v) ? v : def;

    static IntPtr GetHwnd(Dictionary<string, string> o)
    {
        string s = Get(o, "hwnd");
        if (string.IsNullOrWhiteSpace(s)) return IntPtr.Zero;
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return new IntPtr(long.Parse(s.Substring(2), System.Globalization.NumberStyles.HexNumber));
        return new IntPtr(long.Parse(s));
    }

    static int[] GetVks(Dictionary<string, string> o)
    {
        string s = Get(o, "vk");
        if (string.IsNullOrWhiteSpace(s)) return new[] { 0x09, 0x31, 0x70, 0x71, 0x72, 0x73 };
        return s.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim())
                .Select(x => x.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                    ? int.Parse(x.Substring(2), System.Globalization.NumberStyles.HexNumber)
                    : int.Parse(x))
                .ToArray();
    }

    static int CmdList()
    {
        Say("=== top-level windows (visible, non-empty title) ===");
        var found = new List<string>();
        Native.EnumWindows((h, l) =>
        {
            if (!Native.IsWindowVisible(h)) return true;
            var t = Native.Title(h);
            if (string.IsNullOrWhiteSpace(t)) return true;
            string cls = Native.Class(h);
            Native.GetWindowThreadProcessId(h, out uint pid);
            string exe = "";
            try { exe = Process.GetProcessById((int)pid).ProcessName; } catch { }
            var r = Native.Rect(h);
            string probe = (exe + " " + cls + " " + t).ToLowerInvariant();
            bool cand = probe.Contains("digimon") || (exe + " " + cls).ToLowerInvariant().Contains("dmo");
            Say(string.Format("hwnd=0x{0:X}  pid={1}  exe={2}  class={3}  rect={4}x{5}  title={6}{7}",
                h.ToInt64(), pid, exe, cls, r.Width, r.Height, t, cand ? "  <== candidate" : ""));
            if (cand) found.Add(h.ToInt64() + "|" + cls);
            return true;
        }, IntPtr.Zero);

        if (found.Count > 0)
        {
            Say("");
            Say("candidate found - child windows of the first one:");
            DumpChildren(new IntPtr(long.Parse(found[0].Split('|')[0])));
        }
        return 0;
    }

    static void DumpChildren(IntPtr parent)
    {
        Native.EnumChildWindows(parent, (h, l) =>
        {
            var r = Native.Rect(h);
            Say(string.Format("  child hwnd=0x{0:X} class={1} rect={2}x{3} visible={4}",
                h.ToInt64(), Native.Class(h), r.Width, r.Height, Native.IsWindowVisible(h)));
            return true;
        }, IntPtr.Zero);
    }

    static int CmdProbe(Dictionary<string, string> o)
    {
        IntPtr hwnd = ResolveTarget(o);
        if (hwnd == IntPtr.Zero) return 2;

        int timeout = GetInt(o, "timeout", 2000);
        uint flags = 0x0001 | 0x0002;
        if (Get(o, "noabort") != null) flags = 0x0001;

        DescribeTarget(hwnd);
        Say(string.Format("timeout={0}ms  flags=0x{1:X}  (SMTO_BLOCK{2})", timeout, flags, flags == 3 ? "|SMTO_ABORTIFHUNG" : ""));
        Say("");

        foreach (int vk in GetVks(o))
        {
            Say(string.Format("--- VK 0x{0:X2} ({1}) ---", vk, Native.VkName(vk)));
            short before = Native.GetAsyncKeyState(vk);
            Say(string.Format("  async-state before      = 0x{0:X4}", before & 0xFFFF));

            IntPtr lpDown = Native.MakeKeyLParam(vk, false, Native.IsExtended(vk));
            IntPtr lpUp = Native.MakeKeyLParam(vk, true, Native.IsExtended(vk));
            Say(string.Format("  lParam down=0x{0:X8} up=0x{1:X8}", lpDown.ToInt64() & 0xFFFFFFFF, lpUp.ToInt64() & 0xFFFFFFFF));

            IntPtr res;
            var sw = Stopwatch.StartNew();
            IntPtr ok = Native.SendMessageTimeoutW(hwnd, Native.WM_KEYDOWN, new IntPtr(vk), lpDown, flags, (uint)timeout, out res);
            sw.Stop();
            int err = Marshal.GetLastWin32Error();
            Say(string.Format("  SendMessageTimeout: return={0} result={1} err={2} elapsed={3}ms", ok.ToInt64(), res.ToInt64(), err, sw.ElapsedMilliseconds));

            short afterDown = Native.GetAsyncKeyState(vk);
            Say(string.Format("  async-state after DOWN  = 0x{0:X4}", afterDown & 0xFFFF));

            Thread.Sleep(GetInt(o, "hold", 35));

            bool posted = Native.PostMessageW(hwnd, Native.WM_KEYUP, new IntPtr(vk), lpUp);
            int errUp = Marshal.GetLastWin32Error();
            Say(string.Format("  PostMessage KEYUP: {0}  err={1}", posted, errUp));

            short afterUp = Native.GetAsyncKeyState(vk);
            Say(string.Format("  async-state after UP    = 0x{0:X4}", afterUp & 0xFFFF));

            Verdict(ok, err, afterDown, afterUp, timeout);
            Say("");
            Thread.Sleep(GetInt(o, "gap", 120));
        }
        return 0;
    }

    static void Verdict(IntPtr ok, int err, short afterDown, short afterUp, int timeout)
    {
        if (ok == IntPtr.Zero)
        {
            if (err == 1460) Say("  >> TIMEOUT: pump did not process within " + timeout + "ms -> raise -timeout or the game is not pumping", "ERR");
            else if (err == 0) Say("  >> WndProc returned 0 (normal) - not evidence of any effect", "WARN");
            else Say(string.Format("  >> SendMessageTimeout failed err={0} (0x{0:X})", err), "ERR");
        }
        if ((afterDown & 0x8000) == 0)
            Say("  >> async-state NOT down -> polling handlers cannot see this key (H1) -> needs SendInput or GetDeviceState hook", "ERR");
        else
            Say("  >> async-state is down -> polling handlers can see this key", "OK");
        if ((afterDown & 0x8000) != 0 && (afterUp & 0x8000) == 0)
            Say("  >> key released after KEYUP (expected)", "OK");
    }

    static int CmdSendInput(Dictionary<string, string> o)
    {
        IntPtr hwnd = ResolveTarget(o);
        if (hwnd != IntPtr.Zero) { DescribeTarget(hwnd); Native.SetForegroundWindow(hwnd); Thread.Sleep(400); }

        foreach (int vk in GetVks(o))
        {
            Say(string.Format("--- SendInput VK 0x{0:X2} ({1}) ---", vk, Native.VkName(vk)));
            if (!Native.SendKey(vk, true)) Say("  SendInput DOWN failed err=" + Marshal.GetLastWin32Error(), "ERR");
            Thread.Sleep(GetInt(o, "hold", 45));
            short mid = Native.GetAsyncKeyState(vk);
            if (!Native.SendKey(vk, false)) Say("  SendInput UP failed err=" + Marshal.GetLastWin32Error(), "ERR");
            bool down = (mid & 0x8000) != 0;
            Say(string.Format("  async-state while held = 0x{0:X4} {1}", mid & 0xFFFF, down ? "(down - correct)" : "(NOT down - wrong)"), down ? "OK" : "ERR");
            Thread.Sleep(150);
        }
        return 0;
    }

    static int CmdCapture(Dictionary<string, string> o)
    {
        IntPtr hwnd = ResolveTarget(o);
        if (hwnd == IntPtr.Zero) return 2;
        DescribeTarget(hwnd);
        CaptureAndAnalyze(hwnd, "visible");
        if (Get(o, "cover") != null)
        {
            using (var f = MakeCover(hwnd))
            {
                Thread.Sleep(900);
                CaptureAndAnalyze(hwnd, "covered");
            }
        }
        return 0;
    }

    static void CaptureAndAnalyze(IntPtr hwnd, string tag)
    {
        var r = Native.Rect(hwnd);
        if (r.Width <= 0 || r.Height <= 0) { Say("[" + tag + "] bad rect", "ERR"); return; }

        var dir = Path.Combine(OutDir, "shots");
        Directory.CreateDirectory(dir);

        var methods = new (string Name, Func<Bitmap> Fn)[]
        {
            ("printwindow_fullcontent", () => Native.PrintWindowBitmap(hwnd, r, 0x2)),
            ("printwindow_plain",       () => Native.PrintWindowBitmap(hwnd, r, 0x0)),
            ("bitblt",                  () => Native.BitBltBitmap(hwnd, r)),
        };

        foreach (var (name, fn) in methods)
        {
            using var bmp = fn();
            if (bmp == null) { Say("[" + tag + "/" + name + "] returned null", "ERR"); continue; }

            string file = Path.Combine(dir, tag + "_" + name + "_" + DateTime.Now.ToString("HHmmss") + ".png");
            try { bmp.Save(file, ImageFormat.Png); } catch { file = "(save failed)"; }

            var m = Metrics.Analyze(bmp);
            Say(string.Format("[{0}/{1}] {2}x{3} black={4} luma={5} sd={6} colors={7} edges={8} => {9}",
                tag, name, bmp.Width, bmp.Height, m.BlackRatio.ToString("P1"), m.MeanLuma.ToString("F1"),
                m.StdDev.ToString("F1"), m.UniqueColors, m.EdgeDensity.ToString("P2"),
                m.Valid ? "VALID" : "CAPTURE INVALID"), m.Valid ? "OK" : "ERR");
            foreach (var f in m.Failures) Say("    FAIL: " + f, "ERR");
            Say("    file: " + file);
        }
    }

    static WinForms.Form MakeCover(IntPtr hwnd)
    {
        var r = Native.Rect(hwnd);
        int w = Math.Min(520, Math.Max(200, r.Width - 80));
        int h = Math.Min(380, Math.Max(160, r.Height - 80));
        var f = new WinForms.Form
        {
            Text = "DMO cover (diag)",
            FormBorderStyle = WinForms.FormBorderStyle.None,
            StartPosition = WinForms.FormStartPosition.Manual,
            BackColor = Color.Magenta,
            TopMost = true,
            Bounds = new Rectangle(r.Left + 40, r.Top + 40, w, h)
        };
        f.Show();
        for (int i = 0; i < 30; i++) { WinForms.Application.DoEvents(); Thread.Sleep(20); }
        Say(string.Format("[cover] showing at {0},{1} {2}x{3}", f.Bounds.X, f.Bounds.Y, f.Bounds.Width, f.Bounds.Height));
        return f;
    }

    static int CmdFull(Dictionary<string, string> o)
    {
        IntPtr hwnd = ResolveTarget(o);
        if (hwnd == IntPtr.Zero) return 2;

        Section("0. target");
        DescribeTarget(hwnd);

        Section("A. capture - game in front");
        Native.SetForegroundWindow(hwnd); Thread.Sleep(700);
        CaptureAndAnalyze(hwnd, "A_visible");

        Section("B. message probe - game in front (Step 4)");
        CmdProbe(o);

        Section("C. foreground SendInput baseline (Step 3)");
        CmdSendInput(o);

        Section("D. capture - occluded (Step 5)");
        using (var f = MakeCover(hwnd))
        {
            Thread.Sleep(900);
            CaptureAndAnalyze(hwnd, "D_covered");

            Section("E. message probe - occluded");
            CmdProbe(o);
        }

        Section("how to read this");
        Say("A and D must both be VALID, otherwise do not advance");
        Say("B ok + E fails     -> focus / async state");
        Say("B fails + C ok     -> handler does not trust messages -> Path B (GetDeviceState hook)");
        Say("C fails            -> key binding problem, not a background problem");
        return 0;
    }

    static IntPtr ResolveTarget(Dictionary<string, string> o)
    {
        var h = GetHwnd(o);
        if (h != IntPtr.Zero) return h;

        string pidS = Get(o, "pid");
        if (!string.IsNullOrWhiteSpace(pidS))
        {
            int pid = int.Parse(pidS);
            var p = Process.GetProcessById(pid);
            if (p.MainWindowHandle == IntPtr.Zero) { Say("pid " + pid + " has no MainWindowHandle - pass -hwnd", "ERR"); return IntPtr.Zero; }
            return p.MainWindowHandle;
        }

        foreach (var p in Process.GetProcesses())
        {
            try
            {
                string n = p.ProcessName.ToLowerInvariant();
                if ((n.Contains("digimon") || n.Contains("dmo")) && p.MainWindowHandle != IntPtr.Zero)
                {
                    Say("auto-detect pid=" + p.Id + " exe=" + p.ProcessName, "WARN");
                    return p.MainWindowHandle;
                }
            }
            catch { }
        }
        Say("no target found - run list then pass -hwnd 0x...", "ERR");
        return IntPtr.Zero;
    }

    static void DescribeTarget(IntPtr hwnd)
    {
        Native.GetWindowThreadProcessId(hwnd, out uint pid);
        string exe = "";
        try { exe = Process.GetProcessById((int)pid).ProcessName; } catch { }
        var r = Native.Rect(hwnd);
        Say(string.Format("target hwnd=0x{0:X} pid={1} exe={2}", hwnd.ToInt64(), pid, exe));
        Say(string.Format("  class={0}  parent=0x{1:X}  rect={2},{3} {4}x{5}", Native.Class(hwnd), Native.GetParent(hwnd).ToInt64(), r.Left, r.Top, r.Width, r.Height));
        Say("  title=" + Native.Title(hwnd));
        Say(string.Format("  foreground=0x{0:X}", Native.GetForegroundWindow().ToInt64()));
    }

    static void Section(string t) { Say(""); Say("==== " + t + " ===="); }

    static void Say(string m, string lvl = "INFO")
    {
        string line = lvl == "INFO" ? m : "[" + lvl + "] " + m;
        Console.WriteLine(line);
        R.AppendLine(line);
    }

    static void Flush()
    {
        try { File.WriteAllText(Path.Combine(OutDir, "diag-report.txt"), R.ToString(), new UTF8Encoding(false)); }
        catch { }
    }

    static int Help()
    {
        Say("DmoDiag - background input/capture diagnostic");
        Say("  list");
        Say("  probe     -hwnd 0x.. | -pid N  [-vk 0x09,0x31] [-timeout 2000] [-hold 35] [-noabort]");
        Say("  sendinput -hwnd .. | -pid N   [-vk ..]");
        Say("  capture   -hwnd ..  [-cover]");
        Say("  full      -hwnd .. | -pid N   (runs A-E)");
        Say("  [-out DIR]  report/screenshot directory");
        return 1;
    }
}