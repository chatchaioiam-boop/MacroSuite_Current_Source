namespace DMO.VisualMacro.Services;

// Shared key-name validation used by the injected x86 DirectInput Hook bridge.
public static class BackgroundInput
{
    private static readonly Dictionary<string,uint> Vk = BuildMap();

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
        }) d[k]=v;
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

}
