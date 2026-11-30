using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MacroSuite.App.Macro;

public static class MacroSerializer
{
    sealed class Dto
    {
        public string Name { get; set; } = "untitled";
        public int LoopCount { get; set; } = 1;
        public int JitterMs { get; set; }
        public double SpeedScale { get; set; } = 1.0;
        public int StartDelayMs { get; set; } = 800;
        public List<EventDto> Events { get; set; } = new();
    }

    sealed class EventDto
    {
        public string T { get; set; } = "key";
        public long At { get; set; }
        public int A { get; set; }
        public int B { get; set; }
        public bool F { get; set; }
    }

    static readonly JsonSerializerOptions Opt = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault
    };

    public static void Save(MacroDocument doc, string path)
    {
        var dto = new Dto
        {
            Name = doc.Name, LoopCount = doc.LoopCount, JitterMs = doc.JitterMs,
            SpeedScale = doc.SpeedScale, StartDelayMs = doc.StartDelayMs,
            Events = doc.Events.Select(e => e switch
            {
                KeyEvent k => new EventDto { T = "key", At = k.AtMs, A = k.Vk, F = k.Down, B = k.Extended ? 1 : 0 },
                MouseMoveEvent m => new EventDto { T = "move", At = m.AtMs, A = m.X, B = m.Y },
                MouseButtonEvent b => new EventDto { T = "btn", At = b.AtMs, A = b.Button, F = b.Down },
                WheelEvent w => new EventDto { T = "wheel", At = w.AtMs, A = w.Delta },
                _ => new EventDto { At = e.AtMs }
            }).ToList()
        };
        File.WriteAllText(path, JsonSerializer.Serialize(dto, Opt));
    }

    public static MacroDocument Load(string path)
    {
        var dto = JsonSerializer.Deserialize<Dto>(File.ReadAllText(path), Opt)
                  ?? throw new InvalidDataException("ไฟล์มาโครว่าง");
        var doc = new MacroDocument
        {
            Name = dto.Name, LoopCount = dto.LoopCount, JitterMs = dto.JitterMs,
            SpeedScale = dto.SpeedScale, StartDelayMs = dto.StartDelayMs
        };
        foreach (var e in dto.Events.OrderBy(x => x.At))
        {
            switch (e.T)
            {
                case "key": doc.Events.Add(new KeyEvent(e.At, e.A, e.F, e.B != 0)); break;
                case "move": doc.Events.Add(new MouseMoveEvent(e.At, e.A, e.B)); break;
                case "btn": doc.Events.Add(new MouseButtonEvent(e.At, e.A, e.F)); break;
                case "wheel": doc.Events.Add(new WheelEvent(e.At, e.A)); break;
            }
        }
        return doc;
    }
}