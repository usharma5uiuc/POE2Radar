namespace POE2Radar.Core.Game;

/// <summary>
/// Stores byte patterns for AOB-scanning PoE.exe's .text section to locate global pointer slots.
/// Each pattern targets a REX.W MOV reg,[RIP+rel32] instruction that loads a root game object.
///
/// How to populate after a PoE patch:
///   1. Run: POE2Radar.Research --discover-aob
///      (requires PoE running + POEMCP active to supply the ground-truth addresses)
///   2. The tool prints pattern literals like:
///         new byte?[] { 0x48, 0x8B, 0x0D, null, null, null, null, 0xE8, ... }
///         // DispOffset=3, InstrLen=7
///   3. Paste into the appropriate array below.
///
/// How patterns are used at runtime:
///   AobScanner.ScanForResolvedAddresses finds .text matches, resolves RIP+disp â†’ global slot address.
///   ReadPointer(slotAddress) = the live heap address of the game object.
///   If no patterns are stored (arrays empty), startup falls back to value-scan (--hp N argument).
/// </summary>
public static class AobPatterns
{
    public sealed record Pattern(
        byte?[] Bytes,
        int DispOffset,
        int InstrLen,
        string Description);

    /// <summary>
    /// Patterns that RIP-reference the global pointer slot for IngameState.
    /// The resolved slot address, when dereferenced, gives the IngameState heap object.
    ///
    /// Populate by running: POE2Radar.Research --discover-aob
    /// </summary>
    public static readonly Pattern[] IngameStateRefs =
    [
        new Pattern(
            Bytes: new byte?[] {
                0x8B, 0xC7, 0x48, 0x83, 0xC4, 0x40, 0x5F, 0xC3,
                0x48, 0x8B, 0x05, null, null, null, null,
                0x48, 0x89, 0x07, 0x48
            },
            // Pattern includes 8 prefix bytes before the MOV — adjust offsets accordingly.
            // Instruction-relative DispOffset=3, InstrLen=7 → pattern-relative 8+3=11, 8+7=15.
            DispOffset:  11,
            InstrLen:    15,
            Description: "IngameState global slot — PoE build 2026-05-05 (validated by --discover-aob)"),
    ];

    /// <summary>
    /// PoE2 "Game States" pattern (GameHelper2 StaticOffsetsPatterns.cs):
    ///   <c>48 39 2D ^ ?? ?? ?? ?? 0F 85</c>
    /// The instruction is <c>cmp [rip+rel32], rbp</c> (48 39 2D + rel32 = 7 bytes); the rel32
    /// resolves to the GameStates global pointer slot. Deref the slot → GameState root.
    /// The trailing <c>0F 85</c> (jnz opcode) is included for uniqueness, but its rel32 is NOT:
    /// pinning that displacement broke the scan outright in the 2026-09-05 league patch. The opcode
    /// alone still narrows .text to a handful of slots, and <c>Bootstrap</c>/<c>--recover</c> pick the
    /// right one by validating the chain.
    /// </summary>
    public static readonly Pattern[] GameStateRefs =
    [
        new Pattern(
            Bytes: new byte?[] {
                0x48, 0x39, 0x2D, null, null, null, null,
                0x0F, 0x85, null, null, null, null,
                0xB9, null, null, null, null,
                0xE8, null, null, null, null,
                0x48, 0x8B, 0xF8,
                0x48, 0x89, 0x44, 0x24, 0x50
            },
            DispOffset:  3,   // rel32 starts after 48 39 2D
            InstrLen:    7,   // cmp [rip+rel32], rbp
            Description: "PoE2 GameStates global slot (GameHelper2 'Game States')"),
    ];

    /// <summary>Loaded-files root (GameHelper2 'File Root', unvalidated on our build):
    /// <c>48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 48 8B 05 ^ ?? ?? ?? ?? 48 83 C4 28</c>. The resolved global slot
    /// holds a pointer to 16 root buckets of (path hash, FileInfo*) entries (FileInfo: path std::wstring +0x08,
    /// area-change count +0x38). Basis for preload alerts.</summary>
    public static readonly Pattern[] FileRootRefs =
    [
        new Pattern(
            Bytes: new byte?[] {
                0x48, 0x8D, 0x0D, null, null, null, null,
                0xE8, null, null, null, null,
                0x48, 0x8B, 0x05, null, null, null, null,
                0x48, 0x83, 0xC4, 0x28
            },
            DispOffset:  15,  // mov rax, [rip+rel32] at pattern +12
            InstrLen:    19,
            Description: "PoE2 loaded-files root slot (GameHelper2 'File Root')"),
    ];

    /// <summary>Area-change counter (GameHelper2 'AreaChangeCounter'): <c>FF 05 ^ ?? ?? ?? ?? 49 8B 16 44 0F B6 8A</c>,
    /// <c>inc dword [rip+rel32]</c>. The resolved address IS the int counter (no deref); a FileInfo whose
    /// area-change count equals it was loaded for the current area.</summary>
    public static readonly Pattern[] AreaChangeCounterRefs =
    [
        new Pattern(
            Bytes: new byte?[] { 0xFF, 0x05, null, null, null, null, 0x49, 0x8B, 0x16, 0x44, 0x0F, 0xB6, 0x8A },
            DispOffset:  2,
            InstrLen:    6,
            Description: "PoE2 area-change counter (GameHelper2 'AreaChangeCounter')"),
    ];

    // Future root objects can be added here in the same form:
    //
    // public static readonly Pattern[] FileRootRefs = [];

    /// <summary>
    /// Pattern that locates a <b>field-offset</b> within a struct, by matching an instruction
    /// whose displacement IS the field offset. Example: <c>mov rax, [rdx+0x218]</c> bytes
    /// <c>48 8B 82 18 02 00 00</c> — the four <c>18 02 00 00</c> bytes encode the offset.
    ///
    /// <para>To extract the offset after a patch:</para>
    /// <list type="number">
    ///   <item>AOB-scan for the surrounding pattern (the wildcards mark the disp bytes).</item>
    ///   <item>Read <see cref="DispWidth"/> bytes at <see cref="DispOffsetInMatch"/> within the
    ///         matched bytes — that's the new field offset (sign-extended for disp8).</item>
    /// </list>
    ///
    /// <para><b>Stability requires a unique signature.</b> The bare instruction shape
    /// (<c>48 8B 82 ?? ?? ?? ??</c>) repeats throughout PoE.exe — without surrounding context
    /// the pattern matches many unrelated accesses. Each catalog entry needs enough prefix or
    /// suffix bytes that exactly one match exists in <c>.text</c>. Generating those signatures
    /// is currently manual disassembly work; <see cref="AobScanner.FindFieldAccessHits"/>
    /// helps by listing every candidate hit with surrounding context.</para>
    /// </summary>
    public sealed record FieldOffsetPattern(
        string FieldName,
        byte?[] Bytes,
        int     DispOffsetInMatch,   // byte position WITHIN Bytes where the displacement starts
        int     DispWidth,           // 1 (disp8 sign-extended) or 4 (disp32)
        string  Description);

    /// <summary>
    /// Catalog of field-offset patterns. Empty for now — populating requires manual
    /// disassembly to find unique-enough surrounding bytes per offset. Once an entry exists,
    /// <see cref="AobScanner.ExtractFieldOffset"/> recovers the new value automatically per
    /// patch.
    /// </summary>
    public static readonly FieldOffsetPattern[] FieldPatterns = Array.Empty<FieldOffsetPattern>();

    /// <summary>
    /// GameHelper2 "Terrain Rotation Selector" + "Terrain Rotator Helper" live in one function.
    /// The long pattern is unique; both RIP LEAs are resolved from the same match
    /// (<see cref="TerrainHeightGrid.TryReadRotationTables"/>).
    ///   <c>48 8D 0D ^</c> → 9-byte selector (example 00 03 02 01 04 05 06 07 08)
    ///   <c>48 8D 05 ^</c> → 25-byte rotator helper
    /// </summary>
    public static readonly Pattern TerrainRotatorFunction = new(
        Bytes: new byte?[]
        {
            0x48, 0x83, 0xEC, 0x38,
            0x41, 0x0F, 0xB6, 0xC0,
            0x4C, 0x8B, 0xD1,
            0x4C, 0x8B, 0xCA,
            0x48, 0x8D, 0x0D, null, null, null, null,
            0x44, 0x0F, 0xB6, 0x04, 0x08,
            0xB8, 0x08, 0x00, 0x00, 0x00,
            0x8B, 0x0A,
            0x44, 0x3B, 0xC0,
            0x89, 0x4C, 0x24, 0x24,
            0xBA, 0x16, 0x00, 0x00, 0x00,
            0x44, 0x0F, 0x47, 0xC0,
            0x48, 0x8D, 0x05, null, null, null, null,
        },
        DispOffset: 52, // last lea rax,[rip+rel32] — Rotator Helper
        InstrLen: 56,
        Description: "PoE2 terrain rotator function (GameHelper2 'Terrain Rotator Helper')");
}
