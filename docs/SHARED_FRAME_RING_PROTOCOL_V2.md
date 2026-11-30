# Shared Frame Ring Protocol v2

This protocol is used by MacroSuite FrameGrab. A producer and reader must use the same version and synchronization contract. Version 1 is intentionally rejected because its sequence write overlapped the Stride field and the reader did not follow the producer's rotating slot.

## Mapping layout

- Header: 64 bytes.
- Slots: 3 fixed-capacity payload slots immediately after the header.
- Total mapping size: `64 + slotCapacityBytes * 3`.
- Pixel format: BGRA32.
- Producer creates the named mapping; reader opens an existing mapping.
- Both sides open the named mutex `Local\MacroSuite.FrameGrab.{uppercase SHA-256 hex of UTF-8 mapping name}`.
- All header and payload reads/writes occur while holding that mutex. A reader must not read the mapping without the mutex.

## Header (little-endian, 64 bytes)

| Offset | Type | Field | Meaning |
|---:|---|---|---|
| 0 | uint32 | Magic | `0x4D534652` |
| 4 | uint16 | Version | `2` |
| 6 | uint16 | SlotCount | `3` |
| 8 | uint64 | ProducerSeq | Monotonically increasing published-frame sequence; zero means no frame yet |
| 16 | int32 | ActiveSlot | Slot index 0..2; -1 before first frame |
| 20 | int32 | Width | Frame width |
| 24 | int32 | Height | Frame height |
| 28 | int32 | Stride | Bytes per row, at least width * 4 |
| 32 | int32 | PayloadLength | Exactly Stride * Height |
| 36 | uint32 | SlotCapacity | Bytes per slot, fixed at producer creation |
| 40 | int64 | TimestampTicks | Provider timestamp |
| 48 | int64 | Reserved1 | Reserved |
| 56 | int64 | Reserved2 | Reserved |

## Producer publication

1. Validate positive dimensions, `Stride >= Width * 4`, checked arithmetic, and payload length no larger than slot capacity.
2. Acquire the named mutex.
3. Select the next slot (round-robin).
4. Copy exactly `Stride * Height` bytes from the synchronous FrameView pointer.
5. Write the complete header with the selected slot and incremented sequence.
6. Flush the view and release the mutex.

The producer must not copy the configured maximum slot size from a smaller frame pointer.

## Reader consumption

1. Acquire the same named mutex.
2. Read and validate magic, version, slot count, active slot, dimensions, stride, payload length, and mapping capacity.
3. If sequence is zero or equals the last consumed sequence, return no new frame.
4. Copy exactly PayloadLength bytes from `64 + ActiveSlot * slotCapacityBytes`.
5. Store the consumed sequence and release the mutex.

## Compatibility and failure behavior

- Version 1 is incompatible and must not be auto-interpreted as version 2.
- Unknown versions, malformed dimensions, invalid slot indices, overflow, or payload lengths exceeding capacity are errors.
- A mutex timeout means no frame was read/written during that attempt; retry later.
- Mapping names must be unique per producer instance.
- The reader receives frames only. It does not create or synthesize a producer.
- This document defines the contract; an external producer is compatible only if it implements every layout and synchronization rule above.
