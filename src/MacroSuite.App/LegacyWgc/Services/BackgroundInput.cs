using System.ComponentModel;
using System.Runtime.InteropServices;
using DMO.VisualMacro.Models;

namespace DMO.VisualMacro.Services;

public static class BackgroundInput
{
    private const uint WM_KEYDOWN=0x0100, WM_KEYUP=0x0101, WM_SYSKEYDOWN=0x0104, WM_SYSKEYUP=0x0105;
    private const uint SMTO_BLOCK=0x1, SMTO_ABORTIFHUNG=0x2, SMTO_ERRORONEXIT=0x20;
    private static readonly Dictionary<string,uint> Vk = BuildMap();

    [DllImport("user32.dll", SetLastError=true)] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll", SetLastError=true)] private static extern uint MapVirtualKeyW(uint code, uint mapType);
    [DllImport("user32.dll", SetLastError=true)] private static extern nint SendMessageTimeoutW(nint hwnd,uint msg,nuint wParam,nint lParam,uint flags,uint timeout,out nuint result);
    [DllImport("user32.dll", SetLastError=true)] private static extern bool PostMessageW(nint hwnd,uint msg,nuint wParam,nint lParam);

    private static Dictionary<string,uint> BuildMap()
    {
        var d = new Dictionary<string,uint>();
        for (int i=0;i<=9;i++) d[i.ToString()] = (uint)(0x30+i);
        for (int i=1;i<=12;i++) d[$"F{i}"] = (uint)(0x6F+i);
        foreach (var (k,v) in new Dictionary<string,uint>{
            {"TAB",9},{"SPACE",32},{"ENTER",13},{"ESC",27},{"PAUSE",19},{"ALT",18},
            {"CTRL",17},{"SHIFT",16},{"BACKSPACE",8},{"DELETE",46},{"INSERT",45},
            {"HOME",36},{"END",35},{"PAGEUP",33},{"PAGEDOWN",34},
            {"UP",38},{"DOWN",40},{"LEFT",37},{"RIGHT",39}
        })
            d[k]=v;
        foreach (char c in "ABCDEFGHIJKLMNOPQRSTUVWXYZ") d[c.ToString()] = c;
        return d;
    }

    public static string[] ParseKeys(string value)
    {
        var keys = value.ToUpperInvariant().Replace(',', ' ').Split(' ',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);
        if (keys.Length==0) throw new ArgumentException("กรุณาระบุปุ่ม");
        foreach (var k in keys) if (!Vk.ContainsKey(k)) throw new ArgumentException($"ไม่รองรับปุ่ม {k}");
        return keys;
    }

    private static nint MakeLParam(uint vk, bool up)
    {
        uint scan = MapVirtualKeyW(vk,0) & 0xFF;
        bool extended = new uint[]{0x25,0x26,0x27,0x28,0x21,0x22,0x23,0x24,0x2D,0x2E}.Contains(vk);
        long lp = 1L | ((long)scan<<16) | (extended ? 1L<<24 : 0);
        if (vk==0x12) lp |= 1L<<29;
        if (up) lp |= (1L<<30)|(1L<<31);
        return (nint)lp;
    }

    private static void SendSync(nint hwnd,uint msg,uint vk,nint lp,uint timeoutMs)
    {
        Marshal.SetLastPInvokeError(0);
        var ok = SendMessageTimeoutW(hwnd,msg,vk,lp,SMTO_BLOCK|SMTO_ABORTIFHUNG|SMTO_ERRORONEXIT,Math.Max(1,timeoutMs),out _);
        if (ok==0)
        {
            int error=Marshal.GetLastPInvokeError();
            if (error!=0) throw new Win32Exception(error);
            throw new TimeoutException($"SendMessageTimeout หมดเวลา HWND=0x{hwnd.ToInt64():X}");
        }
    }

    public static void SendKey(nint hwnd,string key,double holdSeconds=0.035,uint timeoutMs=500)
    {
        if (hwnd==0 || !IsWindow(hwnd)) throw new ArgumentException($"HWND ไม่ถูกต้อง: {hwnd}");
        key=key.Trim().ToUpperInvariant();
        if (!Vk.TryGetValue(key,out uint vk)) throw new ArgumentException($"ไม่รองรับปุ่ม: {key}");
        bool alt=vk==0x12;
        uint down=alt?WM_SYSKEYDOWN:WM_KEYDOWN, up=alt?WM_SYSKEYUP:WM_KEYUP;
        SendSync(hwnd,down,vk,MakeLParam(vk,false),timeoutMs);
        try { if (holdSeconds>0) Thread.Sleep(TimeSpan.FromSeconds(holdSeconds)); }
        finally
        {
            SendSync(hwnd,up,vk,MakeLParam(vk,true),timeoutMs);
        }
    }

    public static void SendSequence(nint mainHwnd,string mode,string sequence,double keyDelay,CancellationToken token,Action<string> log)
    {
        foreach (var key in ParseKeys(sequence))
        {
            token.ThrowIfCancellationRequested();
            var targets=WindowFinder.GetInputTargets(mainHwnd,mode);
            if (mode.Equals("fallback",StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    SendKey(targets[0],key);
                    log($"ส่ง {key} ผ่าน Main HWND=0x{targets[0].ToInt64():X}");
                }
                catch(Exception mainError)
                {
                    if(targets.Count<2) throw new InvalidOperationException($"Main HWND ส่ง {key} ไม่สำเร็จ และไม่พบ Child HWND สำหรับ fallback",mainError);
                    log($"Main HWND ส่ง {key} ไม่สำเร็จ; fallback ไป Child: {mainError.Message}");
                    SendKey(targets[1],key);
                    log($"ส่ง {key} ผ่าน Child HWND=0x{targets[1].ToInt64():X}");
                }
            }
            else
            {
                int successes=0;
                foreach (var target in targets)
                {
                    try { SendKey(target,key,keyDelay); successes++; log($"ส่ง {key} ไป HWND=0x{target.ToInt64():X} ผ่าน API"); }
                    catch(Exception ex) { log($"ส่ง {key} ไป HWND=0x{target.ToInt64():X} ไม่สำเร็จ: {ex.Message}"); }
                }
                if (successes==0) throw new InvalidOperationException($"ส่งปุ่ม {key} ไม่สำเร็จทุก HWND");
            }
            if (keyDelay>0) token.WaitHandle.WaitOne(TimeSpan.FromSeconds(keyDelay));
            token.ThrowIfCancellationRequested();
        }
    }
}
