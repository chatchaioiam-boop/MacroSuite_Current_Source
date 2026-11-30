using System;

namespace DMO_Visual_Macro.App.Services.Macro;

public sealed class HitCounter
{
    readonly int _required;
    readonly TimeSpan _minSpan;
    int _hits;
    DateTime _first = DateTime.MaxValue;

    public HitCounter(int required, TimeSpan minSpan)
    {
        _required = required;
        _minSpan = minSpan;
    }

    public int Hits => _hits;

    public bool Register(bool matched)
    {
        if (!matched) { Reset(); return false; }
        if (_hits == 0) _first = DateTime.UtcNow;
        if (DateTime.UtcNow - _first >= _minSpan) _hits++;
        return _hits >= _required;
    }

    public void Reset()
    {
        _hits = 0;
        _first = DateTime.MaxValue;
    }
}