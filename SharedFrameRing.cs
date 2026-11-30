using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using MacroSuite.Capture.Abstractions;

namespace MacroSuite.FrameGrab;

[StructLayout(LayoutKind.Sequential)]
public struct FrameHeader
{
    public uint Magic;
    public ushort Version;
    public ushort SlotCount;
    public int Width, Height, Stride;
    public ulong ProducerSeq;
    public long TimestampTicks;
}

public sealed class SharedFrameProducer : ICaptureSink, IDisposable
{
    public const uint Magic = 0x4D534652;
    const int HeaderSize = 64;
    const int SlotCount = 3;

    readonly MemoryMappedFile _mmf;
    readonly MemoryMappedViewAccessor _view;
    readonly int _slotSize;
    ulong _seq;
    int _slot;

    public string Name { get; }

    public SharedFrameProducer(string name, int width, int height, int stride)
    {
        Name = name;
        _slotSize = stride * height;
        _mmf = MemoryMappedFile.CreateNew(name, HeaderSize + (long)_slotSize * SlotCount);
        _view = _mmf.CreateViewAccessor(0, HeaderSize + (long)_slotSize * SlotCount);

        var h = new FrameHeader
        {
            Magic = Magic, Version = 1, SlotCount = SlotCount,
            Width = width, Height = height, Stride = stride
        };
        _view.Write(0, ref h);
    }

    public void OnFrame(in FrameView frame)
    {
        if (frame.Stride * frame.Height > _slotSize) return;
        _slot = (_slot + 1) % SlotCount;
        _seq++;
        _view.Write(16, ref _seq);

        long offset = HeaderSize + (long)_slot * _slotSize;
        var src = new byte[_slotSize];
        Marshal.Copy(frame.Data, src, 0, _slotSize);
        _view.WriteArray(offset, src, 0, _slotSize);

        var h = new FrameHeader
        {
            Magic = Magic, Version = 1, SlotCount = SlotCount,
            Width = frame.Width, Height = frame.Height, Stride = frame.Stride,
            TimestampTicks = frame.TimestampTicks
        };
        _view.Write(0, ref h);
        _seq++;
        _view.Write(16, ref _seq);
        _view.Flush();
    }

    public void Dispose() { _view.Dispose(); _mmf.Dispose(); }
}

public sealed class SharedFrameReader : IDisposable
{
    readonly MemoryMappedViewAccessor _view;
    readonly MemoryMappedFile _mmf;
    public FrameHeader Header;

    public SharedFrameReader(string name)
    {
        _mmf = MemoryMappedFile.OpenExisting(name);
        _view = _mmf.CreateViewAccessor();
        _view.Read(0, out Header);
        if (Header.Magic != SharedFrameProducer.Magic)
            throw new InvalidDataException("shared memory ไม่ใช่ frame ring ของ MacroSuite");
    }

    public bool TryRead(out byte[] buffer, out FrameHeader header)
    {
        _view.Read(16, out ulong s1);
        if ((s1 & 1) != 0) { buffer = Array.Empty<byte>(); header = Header; return false; }

        _view.Read(0, out header);
        buffer = new byte[header.Stride * header.Height];
        _view.ReadArray(64, buffer, 0, buffer.Length);

        _view.Read(16, out ulong s2);
        return s1 == s2;
    }

    public void Dispose() { _view.Dispose(); _mmf.Dispose(); }
}