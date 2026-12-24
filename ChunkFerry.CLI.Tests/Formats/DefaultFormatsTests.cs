using ChunkFerry.CLI.Formats;
using ChunkFerry.CLI.Signing;
using ChunkFerry.Common.Release;
using ChunkFerry.Formats.Uop;
using ChunkFerry.Formats.UoPack;
using ChunkFerry.SDK.Net;
using ChunkFerry.Tests.Formats.UoPack;

namespace ChunkFerry.CLI.Tests.Formats;

public sealed class DefaultFormatsTests
{
    [Fact]
    public void DefaultFormats_RegistersUopAndUoPack()
    {
        var formats = DefaultFormats.Create();

        Assert.Equal([UopFormat.Id, UoPackFormat.Id], formats.FormatIds);
        Assert.True(formats.TryGet("uop-v1", out var uop));
        Assert.IsType<UopFormat>(uop);
        Assert.True(formats.TryGet("uopack-v1", out var pack));
        Assert.IsType<UoPackFormat>(pack);
        Assert.Same(uop, formats.Detect("Data/artLegacyMUL.uop", "MYP\0"u8));
        Assert.Null(formats.Detect("Data/art.mul", "MYP\0"u8));

        var page = SyntheticPack.Kind3(0x4B415050, SyntheticPack.Compressible(new Random(1), 4096), 1024);
        Assert.Same(pack, formats.Detect("art/page_0000.bin", page.AsSpan(0, 64)));
        // A page of an unknown kind is not claimed: it is built plain.
        Assert.Null(formats.Detect("art/page_0000.bin", SyntheticPack.WithKind(0x4B415050, 2, new byte[48])));
    }

    [Fact]
    public void CliTrust_ClientOptions_RegisterDefaultFormats()
    {
        // The one PatchClientOptions factory of patch, repair, scan and verify.
        var options = CliTrust.Build([], allowUnsigned: true, new RetryPolicy());

        Assert.Equal(DefaultFormats.Create().FormatIds, options.Formats.FormatIds);
        Assert.Contains(UoPackFormat.Id, options.Formats.FormatIds);
    }

    [Fact]
    public void ManagedPresets_TryGet_KnownNames()
    {
        Assert.Equal(["uo-pack", "vanilla-uo"], ManagedPresets.Names);
        Assert.True(ManagedPresets.TryGet("uo-pack", out var pack));
        Assert.Same(UoPackPresets.Pack, pack);
        Assert.Equal(ManagedMode.Exact, pack.Mode);
        Assert.Empty(pack.Rules);
        Assert.True(ManagedPresets.TryGet("Vanilla-UO", out var vanilla));
        Assert.Same(UopPresets.VanillaUo, vanilla);
        Assert.False(ManagedPresets.TryGet("nope", out _));
        Assert.False(ManagedPresets.TryGet(null, out _));
    }
}
