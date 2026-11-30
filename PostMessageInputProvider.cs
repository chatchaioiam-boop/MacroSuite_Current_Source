using System.Runtime.InteropServices;

namespace DMO.VisualMacro.Services;

/// <summary>Experimental pure-PostMessage strategy for standard Windows controls.
/// It is never auto-selected; application acceptance must be tested by the user.</summary>
public sealed class PostMessageInputProvider : IInputProvider
{
    private const uint WM_KEYDOWN=0x0100, WM_KEYUP=0x0101, WM_SYSKEYDOWN=0x0104, WM_SYSKEYUP=0x0105;
    [DllImport("user32.dll", SetLastError=true)] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll", SetLastError=true)] private static extern bool PostMessageW(nint hwnd, uint msg, nuint wParam, nint lParam);
    [DllImport("user32.dll", SetLastError=true)] private static extern uint MapVirtualKeyW(uint code, uint mapType);
    private static readonly IReadOnlyDictionary<string,uint> Keys = BuildKeys();
    public string Id => "post-message";
    public string DisplayName => "PostMessage (experimental)";

    private static IReadOnlyDictionary<string,uint> BuildKeys()
    {
        var map = new Dictionary<string,uint>();
        for (int i=0;i<=9;i++) map[i.ToString()] = (uint)(0x30+i);
        for (int i=1;i<=12;i++) map[$"F{i}"] = (uint)(0x6F+i);
        foreach (char c in "ABCDEFGHIJKLMNOPQRSTUVWXYZ") map[c.ToString()] = c;
        foreach (var pair in new Dictionary<string,uint>{{"TAB",9},{"SPACE",32},{"ENTER",13},{"ESC",27},{"ALT",18},{"CTRL",17},{"SHIFT",16},{"BACKSPACE",8},{"DELETE",46},{"INSERT",45},{"HOME",36},{"END",35},{"PAGEUP",33},{"PAGEDOWN",34},{"UP",38},{"DOWN",40},{"LEFT",37},{"RIGHT",39}}) map[pair.Key]=pair.Value;
        return map;
    }
    private static nint MakeLParam(uint vk, bool up)
    {
        uint scan=MapVirtualKeyW(vk,0)&0xff;
        bool ext=new uint[]{0x25,0x26,0x27,0x28,0x21,0x22,0x23,0x24,0x2d,0x2e}.Contains(vk);
        long lp=1L|((long)scan<<16)|(ext?1L<<24:0);
        if(vk==0x12) lp|=1L<<29;
        if(up) lp|=(1L<<30)|(1L<<31);
        return (nint)lp;
    }
    private static void Post(nint hwnd,uint message,uint vk,bool up)
    {
        if(!IsWindow(hwnd)) throw new InvalidOperationException("HWND ไม่ถูกต้อง");
        Marshal.SetLastPInvokeError(0);
        if(!PostMessageW(hwnd,message,vk,MakeLParam(vk,up))) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
    }
    public void SendSequence(nint hwnd,string targetMode,string sequence,double keyDelay,CancellationToken token,Action<string> log)
    {
        foreach(var key in BackgroundInput.ParseKeys(sequence))
        {
            token.ThrowIfCancellationRequested();
            if(!Keys.TryGetValue(key,out uint vk)) throw new ArgumentException($"PostMessage ไม่รองรับปุ่ม {key}");
            bool alt=vk==0x12; uint down=alt?WM_SYSKEYDOWN:WM_KEYDOWN, up=alt?WM_SYSKEYUP:WM_KEYUP;
            var targets=WindowFinder.GetInputTargets(hwnd,targetMode);
            if(targetMode.Equals("fallback",StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    SendTo(targets[0]);
                    log($"PostMessage ส่ง {key} ผ่าน Main HWND=0x{targets[0].ToInt64():X}");
                }
                catch(Exception mainError)
                {
                    if(targets.Count<2) throw new InvalidOperationException($"Main HWND ส่ง {key} ไม่สำเร็จและไม่มี Child fallback",mainError);
                    log($"PostMessage Main ล้มเหลว; ลอง Child: {mainError.Message}");
                    SendTo(targets[1]);
                    log($"PostMessage ส่ง {key} ผ่าน Child HWND=0x{targets[1].ToInt64():X}");
                }
            }
            else
            {
                int sent=0;
                foreach(var target in targets) { SendTo(target); sent++; log($"PostMessage ส่ง {key} ไป HWND=0x{target.ToInt64():X} ผ่าน API (ยังไม่ยืนยันว่าแอปรับปุ่ม)"); }
                if(sent==0) throw new InvalidOperationException($"ไม่พบ HWND สำหรับส่ง {key}");
            }

            void SendTo(nint target)
            {
                Post(target,down,vk,false);
                try { if(keyDelay>0) token.WaitHandle.WaitOne(TimeSpan.FromSeconds(keyDelay)); token.ThrowIfCancellationRequested(); }
                finally { Post(target,up,vk,true); }
            }
        }
    }
}
