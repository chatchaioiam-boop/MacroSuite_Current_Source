namespace DMO.VisualMacro.Services;

public sealed record VisionTelemetry(
    string State,
    string Template,
    double Score,
    bool Matched,
    int StableHits,
    int RequiredHits,
    int FrameWidth,
    int FrameHeight,
    DateTime Timestamp);
