using System.Runtime.InteropServices;
using MacroSuite.Capture.Abstractions;
using MacroSuite.FrameGrab;

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

Assert(Marshal.SizeOf<FrameHeader>() == 64, "FrameHeader must remain 64 bytes");
Assert(Marshal.OffsetOf<FrameHeader>(nameof(FrameHeader.ProducerSeq)).ToInt32() == 8, "ProducerSeq offset");
Assert(Marshal.OffsetOf<FrameHeader>(nameof(FrameHeader.ActiveSlot)).ToInt32() == 16, "ActiveSlot offset");
Assert(Marshal.OffsetOf<FrameHeader>(nameof(FrameHeader.Stride)).ToInt32() == 28, "Stride offset");
Assert(Marshal.OffsetOf<FrameHeader>(nameof(FrameHeader.PayloadLength)).ToInt32() == 32, "PayloadLength offset");

string mappingName = "MacroSuite.FrameGrab.ProtocolTests." + Guid.NewGuid().ToString("N");
const int capacityWidth = 4, capacityHeight = 3, capacityStride = 16;
nint memory = Marshal.AllocHGlobal(capacityStride * capacityHeight);

try
{
    using var producer = new SharedFrameProducer(mappingName, capacityWidth, capacityHeight, capacityStride);
    using var reader = new SharedFrameReader(mappingName);

    Assert(!reader.TryRead(out _, out var empty) && empty.ProducerSeq == 0,
        "Reader must report no frame before the first publication");

    byte[] first = Enumerable.Range(0, 48).Select(x => (byte)(x + 1)).ToArray();
    Marshal.Copy(first, 0, memory, first.Length);
    var frame1 = new FrameView(memory, 4, 3, 16, 123456, 1);
    producer.OnFrame(in frame1);

    Assert(reader.TryRead(out var read1, out var header1), "Reader did not receive first frame");
    Assert(read1.SequenceEqual(first), "First frame payload differs");
    Assert(header1.ProducerSeq == 1 && header1.ActiveSlot == 0, "First frame metadata differs");
    Assert(header1.PayloadLength == 48 && header1.Stride == 16 && header1.SlotCapacity == 48, "First frame bounds differ");
    Assert(!reader.TryRead(out _, out _), "Reader returned a duplicate sequence");

    // Smaller frames must copy only their actual payload, not the full configured slot.
    byte[] second = Enumerable.Range(0, 32).Select(x => (byte)(255 - x)).ToArray();
    Marshal.Copy(second, 0, memory, second.Length);
    var frame2 = new FrameView(memory, 3, 2, 16, 234567, 2);
    producer.OnFrame(in frame2);

    Assert(reader.TryRead(out var read2, out var header2), "Reader did not receive second frame");
    Console.WriteLine($"Second frame: seq={header2.ProducerSeq}, slot={header2.ActiveSlot}, slotCapacity={header2.SlotCapacity}, payload={header2.PayloadLength}, actual={Convert.ToHexString(read2)}, expected={Convert.ToHexString(second)}");
    Assert(read2.SequenceEqual(second), "Second frame payload was over-read or corrupted");
    Assert(header2.ProducerSeq == 2 && header2.ActiveSlot == 1, "Reader did not follow the rotating slot");
    Assert(header2.Width == 3 && header2.Height == 2 && header2.PayloadLength == 32,
        "Second frame dimensions differ");

    var invalid = new FrameView(memory, 4, 3, 4, 345678, 3);
    producer.OnFrame(in invalid);
    Assert(!reader.TryRead(out _, out _), "Invalid stride must not publish a frame");

    Console.WriteLine("PASS: FrameHeader layout, initial state, exact payload bounds, rotating slots, and sequence handling.");
}
finally
{
    Marshal.FreeHGlobal(memory);
}
