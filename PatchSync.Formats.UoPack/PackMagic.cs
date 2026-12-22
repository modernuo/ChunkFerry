namespace PatchSync.Formats.UoPack;

/// <summary>
/// The <see cref="PackFileHeader.Magic"/> values pack-format.md documents: each file type's ASCII tag read as a
/// little-endian u32.
/// </summary>
internal static class PackMagic
{
    /// <summary>Atlas page, <c>page_NNNN.bin</c>.</summary>
    public const uint PPAK = 0x4B415050;

    /// <summary>Sprite table, <c>art/sprites.bin</c>, <c>tex/texmaps.bin</c>.</summary>
    public const uint SPRS = 0x53525053;

    /// <summary>Map region, <c>map/&lt;facet&gt;/r_&lt;rx&gt;_&lt;ry&gt;.bin</c>.</summary>
    public const uint UORG = 0x47524F55;

    /// <summary><c>tiledata.bin</c>.</summary>
    public const uint TILE = 0x454C4954;

    /// <summary><c>hues_raw.bin</c>.</summary>
    public const uint HERW = 0x57524548;

    /// <summary><c>radarcol.bin</c>.</summary>
    public const uint RADC = 0x43444152;

    /// <summary><c>multis.bin</c>.</summary>
    public const uint MLTI = 0x49544C4D;

    /// <summary><c>lights.bin</c>.</summary>
    public const uint LGHT = 0x5448474C;

    /// <summary><c>tileart.bin</c>.</summary>
    public const uint TART = 0x54524154;

    /// <summary><c>equipconv.bin</c>.</summary>
    public const uint EQCV = 0x56435145;

    /// <summary><c>layerrules.bin</c> (optional).</summary>
    public const uint LAYR = 0x5259414C;

    /// <summary><c>lightclass.bin</c> (optional).</summary>
    public const uint LCLS = 0x534C434C;

    /// <summary><c>anim/anim.bin</c>.</summary>
    public const uint ANIM = 0x4D494E41;

    /// <summary><c>anim/palettes.bin</c>.</summary>
    public const uint APAL = 0x4C415041;

    /// <summary><c>anim/animdata.bin</c>.</summary>
    public const uint ANDT = 0x54444E41;

    /// <summary><c>gumps/gumps.bin</c> (a record store).</summary>
    public const uint GUMP = 0x504D5547;

    /// <summary><c>text/fonts.bin</c> (a record store).</summary>
    public const uint FNTA = 0x41544E46;

    /// <summary><c>text/unifont.bin</c> (a record store).</summary>
    public const uint FNTU = 0x55544E46;

    /// <summary><c>text/cliloc.bin</c> (a record store).</summary>
    public const uint CLIL = 0x4C494C43;

    /// <summary><c>text/speech.bin</c>.</summary>
    public const uint SPCH = 0x48435053;

    /// <summary><c>audio/sounds.bin</c> (a record store).</summary>
    public const uint SNDS = 0x53444E53;

    /// <summary><c>audio/music.bin</c> (a record store).</summary>
    public const uint MUSC = 0x4353554D;

    /// <summary><c>multimap.bin</c> (a record store).</summary>
    public const uint MMAP = 0x50414D4D;

    /// <summary><c>skills.bin</c> (a string-list store, which is a record store).</summary>
    public const uint SKLS = 0x534C4B53;

    /// <summary><c>text/stringdict.bin</c> (a string-list store, which is a record store).</summary>
    public const uint STRD = 0x44525453;

    /// <summary><c>skillgrp.bin</c> (not a store).</summary>
    public const uint SKGR = 0x52474B53;

    /// <summary>Optional rendering metadata, <c>render/*.bin</c>.</summary>
    public const uint RMDT = 0x54444D52;

    /// <summary>True for a magic pack-format.md documents for a current file type.</summary>
    /// <remarks>
    /// The retired magics <c>HUES</c> (<c>hues.bin</c>), <c>TLTD</c> (the compact <c>tiledata.bin</c> of older packs)
    /// and <c>TLDX</c> (<c>tiledata_ext.bin</c>) are deliberately not known: readers ignore or refuse those files.
    /// </remarks>
    public static bool IsKnown(uint magic) => magic switch
    {
        PPAK or SPRS or UORG or TILE or HERW or RADC or MLTI or LGHT or TART or EQCV or LAYR or LCLS
            or ANIM or APAL or ANDT or GUMP or FNTA or FNTU or CLIL or SPCH or SNDS or MUSC
            or MMAP or SKLS or STRD or SKGR or RMDT => true,
        _ => false,
    };

    /// <summary>True for the magics of record stores (pack-format.md, "Record stores"), string-list stores included.</summary>
    public static bool IsRecordStore(uint magic) => magic switch
    {
        GUMP or FNTA or FNTU or CLIL or SNDS or MUSC or MMAP or SKLS or STRD => true,
        _ => false,
    };
}
