using ChunkFerry.Formats.Uop;
using ChunkFerry.Formats.UoPack;
using ChunkFerry.SDK.Formats;

namespace ChunkFerry.CLI.Formats;

/// <summary>
/// The format plugins the CLI registers, for builds and for the client commands. Detection is content-gated, so a
/// plugin only claims files it recognizes; everything else is chunked plain. Registered statically (NativeAOT).
/// </summary>
public static class DefaultFormats
{
    public static FormatRegistry Create() => FormatRegistry.Empty.Add(new UopFormat()).Add(new UoPackFormat());
}
