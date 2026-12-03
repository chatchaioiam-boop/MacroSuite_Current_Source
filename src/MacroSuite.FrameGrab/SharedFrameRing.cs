using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using MacroSuite.Capture.Abstractions;

namespace MacroSuite.FrameGrab;

// Version 2 uses an explicit 64-byte layout. The named mutex serializes
// producer/reader access; the sequence identifies newly published frames.
[StructLayout(LayoutKind.Explicit, Size = 64)]
public struct FrameHeader
{
    [FieldOffset(0)] public uint Magic;
    [FieldOffset(4)] public ushort Version;
    [FieldOffset(6)] public ushort SlotCount;
    [FieldOffset(8)] public ulong ProducerSeq;
    [FieldOffset(16)] public int ActiveSlot;
    [FieldOffset(20)] public int Width;
    [FieldOffset(24)] public int Height;
    [FieldOffset(28)] public int Stride;
    [FieldOffset(32)] public int PayloadLength;
    [FieldOffset(36)] public uint SlotCapacity;
    [FieldOffset(40)] public long TimestampTicks;
    [FieldOffset(48)] public long Reserved1;
    [FieldOffset(56)] public long Reserved2;
}

public sealed class SharedFrameProducer : ICaptureSink, IDisposable
{
    public const uint Magic = 0x4D534652;
    public const ushort ProtocolVersion = 2;
    public const int ProtocolHeaderSize = 64;
    public const int ProtocolSlotCount = 3;

    readonly MemoryMappedFile _mmf;
    readonly MemoryMappedViewAccessor _view;
    readonly Mutex _mutex;
    readonly int _slotSize;
    readonly byte[] _copyBuffer;
    readonly long _capacity;
    ulong _sequence;
    int _nextSlot = -1;
    bool _disposed;

    public string Name { get; }

    public SharedFrameProducer(string name, int width, int height, int stride)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("ต้องระบุชื่อ shared memory", nameof(name));
        ValidateDimensions(width, height, stride);

        Name = name;
        _slotSize = checked(stride * height);
        _copyBuffer = new byte[_slotSize];
        _capacity = ProtocolHeaderSize + (long)_slotSize * ProtocolSlotCount;
        _mutex = new Mutex(false, GetMutexName(name));

        try
        {
            _mmf = MemoryMappedFile.CreateNew(name, _capacity, MemoryMappedFileAccess.ReadWrite);
            _view = _mmf.CreateViewAccessor(0, _capacity, MemoryMappedFileAccess.ReadWrite);
            var header = new FrameHeader
            {
                Magic = Magic,
                Version = ProtocolVersion,
                SlotCount = ProtocolSlotCount,
                ActiveSlot = -1,
                Width = width,
                Height = height,
                Stride = stride,
                PayloadLength = 0,
                SlotCapacity = checked((uint)_slotSize),
                ProducerSeq = 0
            };
            _view.Write(0, ref header);
            _view.Flush();
        }
        catch
        {
            _mutex.Dispose();
            throw;
        }
    }

    public void OnFrame(in FrameView frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (frame.Data == 0 || frame.Width <= 0 || frame.Height <= 0 || frame.Stride <= 0)
            return;

        int minimumStride;
        int payloadLength;
        try
        {
            minimumStride = checked(frame.Width * 4); // Providers publish BGRA32.
            payloadLength = checked(frame.Stride * frame.Height);
        }
        catch (OverflowException) { return; }

        if (frame.Stride < minimumStride)
            return;
        if (payloadLength > _slotSize)
            throw new InvalidDataException($"Frame {frame.Width}x{frame.Height} ({payloadLength} bytes) exceeds Shared Memory slot capacity ({_slotSize} bytes)");

        if (!TryEnterMutex(_mutex, 1000))
            return;

        try
        {
            _nextSlot = (_nextSlot + 1) % ProtocolSlotCount;
            long slotOffset = ProtocolHeaderSize + (long)_nextSlot * _slotSize;

            // Copy only the valid frame payload. FrameView.Data is valid only
            // for this synchronous callback.
            Marshal.Copy(frame.Data, _copyBuffer, 0, payloadLength);
            _view.WriteArray(slotOffset, _copyBuffer, 0, payloadLength);

            var header = new FrameHeader
            {
                Magic = Magic,
                Version = ProtocolVersion,
                SlotCount = ProtocolSlotCount,
                ProducerSeq = checked(++_sequence),
                ActiveSlot = _nextSlot,
                Width = frame.Width,
                Height = frame.Height,
                Stride = frame.Stride,
                PayloadLength = payloadLength,
                SlotCapacity = checked((uint)_slotSize),
                TimestampTicks = frame.TimestampTicks
            };

            // Publish metadata last so readers never observe a slot before its pixels.
            _view.Write(0, ref header);
            _view.Flush();
        }
        finally
        {
            _mutex.ReleaseMutex();
        }
    }

    static void ValidateDimensions(int width, int height, int stride)
    {
        if (width <= 0 || height <= 0 || stride <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "ขนาดเฟรมต้องมากกว่า 0");
        if (stride < checked(width * 4))
            throw new ArgumentException("Stride ต้องรองรับ BGRA32 อย่างน้อย width * 4 bytes");
        _ = checked(stride * height);
    }

    internal static string GetMutexName(string name)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(name));
        return @"Local\MacroSuite.FrameGrab." + Convert.ToHexString(hash);
    }

    internal static bool TryEnterMutex(Mutex mutex, int timeoutMs)
    {
        try { return mutex.WaitOne(timeoutMs); }
        catch (AbandonedMutexException) { return true; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _view.Dispose();
        _mmf.Dispose();
        _mutex.Dispose();
    }
}

public sealed class SharedFrameReader : IDisposable
{
    readonly MemoryMappedViewAccessor _view;
    readonly MemoryMappedFile _mmf;
    readonly Mutex _mutex;
    ulong _lastSequence;
    bool _disposed;

    public FrameHeader Header { get; private set; }

    public SharedFrameReader(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("ต้องระบุชื่อ shared memory", nameof(name));

        _mutex = new Mutex(false, SharedFrameProducer.GetMutexName(name));
        try
        {
            _mmf = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.Read);
            _view = _mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);

            if (!SharedFrameProducer.TryEnterMutex(_mutex, 2000))
                throw new TimeoutException("หมดเวลารอ Shared Memory Producer");

            try
            {
                _view.Read(0, out FrameHeader header);
                ValidateHeader(header);
                Header = header;
                _lastSequence = 0; // Allow the first read to return the latest already-published frame.
            }
            finally { _mutex.ReleaseMutex(); }
        }
        catch
        {
            _mutex.Dispose();
            throw;
        }
    }

    public bool TryRead(out byte[] buffer, out FrameHeader header)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        buffer = Array.Empty<byte>();
        header = Header;

        if (!SharedFrameProducer.TryEnterMutex(_mutex, 1000))
            return false;

        try
        {
            _view.Read(0, out header);
            ValidateHeader(header);

            if (header.ProducerSeq == 0 || header.ProducerSeq == _lastSequence)
            {
                Header = header;
                return false;
            }

            buffer = new byte[header.PayloadLength];
            long slotOffset = SharedFrameProducer.ProtocolHeaderSize
                + (long)header.ActiveSlot * GetSlotSizeFromCapacity(header);
            _view.ReadArray(slotOffset, buffer, 0, buffer.Length);

            _lastSequence = header.ProducerSeq;
            Header = header;
            return true;
        }
        catch
        {
            buffer = Array.Empty<byte>();
            header = Header;
            throw;
        }
        finally { _mutex.ReleaseMutex(); }
    }

    // SlotCapacity is explicit in the protocol header. Do not infer it from
    // MemoryMappedViewAccessor.Capacity because Windows may page-align the view.
    int GetSlotSizeFromCapacity(FrameHeader header)
    {
        if (header.SlotCapacity == 0 || header.SlotCapacity > int.MaxValue)
            throw new InvalidDataException("SlotCapacity ไม่ถูกต้อง");
        long requiredCapacity = SharedFrameProducer.ProtocolHeaderSize
            + (long)header.SlotCapacity * SharedFrameProducer.ProtocolSlotCount;
        if (_view.Capacity < requiredCapacity)
            throw new InvalidDataException("Shared Memory mapping เล็กกว่า protocol กำหนด");
        if (header.PayloadLength > header.SlotCapacity)
            throw new InvalidDataException("Payload เกินขนาด slot");
        return checked((int)header.SlotCapacity);
    }

    static void ValidateHeader(FrameHeader header)
    {
        if (header.Magic != SharedFrameProducer.Magic)
            throw new InvalidDataException("shared memory ไม่ใช่ frame ring ของ MacroSuite");
        if (header.Version != SharedFrameProducer.ProtocolVersion)
            throw new InvalidDataException($"ไม่รองรับ Shared Memory protocol version {header.Version}");
        if (header.SlotCount != SharedFrameProducer.ProtocolSlotCount)
            throw new InvalidDataException("จำนวน slot ไม่ตรง protocol");
        if (header.SlotCapacity == 0 || header.SlotCapacity > int.MaxValue)
            throw new InvalidDataException("SlotCapacity ไม่ถูกต้อง");
        if (header.ProducerSeq == 0)
        {
            if (header.ActiveSlot != -1 || header.PayloadLength != 0) 
                throw new InvalidDataException("Header เริ่มต้นไม่ถูกต้อง");
            return;
        }
        if (header.ActiveSlot < 0 || header.ActiveSlot >= header.SlotCount)
            throw new InvalidDataException("ActiveSlot อยู่นอกช่วง");
        if (header.Width <= 0 || header.Height <= 0 || header.Stride < checked(header.Width * 4))
            throw new InvalidDataException("ขนาดเฟรมหรือ Stride ไม่ถูกต้อง");
        if (header.PayloadLength != checked(header.Stride * header.Height))
            throw new InvalidDataException("PayloadLength ไม่ตรงกับ Stride * Height");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _view.Dispose();
        _mmf.Dispose();
        _mutex.Dispose();
    }
}
