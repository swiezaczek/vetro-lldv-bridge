using System;
using System.Buffers.Binary;

namespace LldvBridge;

public enum DvInterfaceMode
{
    LowLatencyOnly = 0,               // 0b00: Low-Latency (LLDV-only — forces Apple TV / Shield / Xbox to LLDV)
    LowLatencyAndHdmi = 1,            // 0b01: Low-Latency + Low-Latency-HDMI
    StandardAndLowLatency = 2,        // 0b10: Standard + Low-Latency
    StandardAndLowLatencyHdmi = 3     // 0b11: Standard + Low-Latency + Low-Latency-HDMI
}

public enum DvColorSpacePreset
{
    DciP3 = 0,
    Bt2020 = 1
}

public sealed record DisplayProfile(
    string PresetId,
    double MaxNits,
    double MinNits,
    DvColorSpacePreset ColorSpace,
    DvInterfaceMode InterfaceMode,
    bool Yuv422_12Bit,
    int DmVersion,       // 0=2.x, 1=3.x, 2=4.x (default 2 => DM 4.x)
    bool GlobalDimming,
    bool BacklightControl,
    int BacklightMinLumaIdx, // 0..3 => 25, 50, 75, 100 cd/m^2
    int Support444Mode,      // 0=none, 1=10b, 2=12b
    int MaxCll,
    int MaxFall)
{
    public static DisplayProfile FromPreset(string? presetId, double? customMaxNits = null, double? customMinNits = null, string? colorSpace = null, string? interfaceMode = null, int? maxCll = null, int? maxFall = null)
    {
        string id = (presetId ?? "s90c-1000").Trim().ToLowerInvariant();
        double maxN = id switch
        {
            "s90c-1000" => 1000.0,
            "s90c-1100" => 1100.0,
            "s90c-1300" => 1300.0,
            "s90c-1500" => 1500.0,
            "custom" => Clamp(customMaxNits ?? 1000.0, 100.0, 4000.0),
            _ => 1000.0
        };
        if (id != "s90c-1000" && id != "s90c-1100" && id != "s90c-1300" && id != "s90c-1500" && id != "custom")
            id = "s90c-1000";

        double minN = id == "custom"
            ? Clamp(customMinNits ?? 0.005, 0.0, 0.1)
            : 0.005;

        DvColorSpacePreset cs = string.Equals(colorSpace, "bt2020", StringComparison.OrdinalIgnoreCase)
            ? DvColorSpacePreset.Bt2020
            : DvColorSpacePreset.DciP3;

        DvInterfaceMode iface = (interfaceMode ?? "lldv-only").Trim().ToLowerInvariant() switch
        {
            "lldv-only" => DvInterfaceMode.LowLatencyOnly,
            "lldv-hdmi" => DvInterfaceMode.LowLatencyAndHdmi,
            "std-lldv" => DvInterfaceMode.StandardAndLowLatency,
            "std-lldv-hdmi" => DvInterfaceMode.StandardAndLowLatencyHdmi,
            _ => DvInterfaceMode.LowLatencyOnly
        };

        int cll = maxCll.HasValue ? Math.Clamp(maxCll.Value, 0, 10000) : (int)Math.Round(maxN);
        int fall = maxFall.HasValue ? Math.Clamp(maxFall.Value, 0, 10000) : Math.Min(cll, 400);

        return new DisplayProfile(
            PresetId: id,
            MaxNits: maxN,
            MinNits: minN,
            ColorSpace: cs,
            InterfaceMode: iface,
            Yuv422_12Bit: true,
            DmVersion: 2, // DM 4.x
            GlobalDimming: false,
            BacklightControl: false,
            BacklightMinLumaIdx: 3, // 100 cd/m^2 standard OLED placeholder when BacklightControl=0
            Support444Mode: 0,
            MaxCll: cll,
            MaxFall: fall);
    }

    private static double Clamp(double v, double lo, double hi)
    {
        if (double.IsNaN(v) || double.IsInfinity(v)) return lo;
        if (v < lo) return lo;
        if (v > hi) return hi;
        return v;
    }
}

public sealed record DecodedVsvdbV2(
    int Version,
    int DmVersionMajor,
    bool Yuv422_12Bit,
    bool BacklightControl,
    bool GlobalDimming,
    int BacklightMinLumaNits,
    DvInterfaceMode InterfaceMode,
    int Support444Mode,
    int TargetMinPq,
    double TargetMinNits,
    int TargetMaxPq,
    double TargetMaxNits,
    double Rx,
    double Ry,
    double Gx,
    double Gy,
    double Bx,
    double By);

/// <summary>
/// Bit-exact Dolby Vision VSVDB Version 2 (12-byte CTA-861.3 Extended Tag 0x01, OUI 00-D0-46)
/// encoder &amp; decoder matching LinuxTV v4l-utils edid-decode (parse-cta-block.cpp::cta_dolby_video).
/// Also provides synchronized 27-byte CTA-861.3 HDR10 Static Metadata DRM InfoFrame generation for Stage 2.
/// </summary>
public static class VsvdbCodec
{
    public const int VsvdbLength = 12;
    public const byte HeaderTag = 0xEB;      // (7 << 5) | 11
    public const byte ExtendedTagVsvdb = 0x01;
    public const byte DolbyOui0 = 0x46;
    public const byte DolbyOui1 = 0xD0;
    public const byte DolbyOui2 = 0x00;

    // SMPTE ST.2084 PQ constants
    private const double M1 = 2610.0 / 16384.0;
    private const double M2 = 2523.0 / 32.0;
    private const double C1 = 3424.0 / 4096.0;
    private const double C2 = 2413.0 / 128.0;
    private const double C3 = 2392.0 / 128.0;

    public static double NitsToPqNormalized(double nits)
    {
        if (nits <= 0.0) return 0.0;
        double y = Math.Min(nits, 10000.0) / 10000.0;
        double ym1 = Math.Pow(y, M1);
        double num = C1 + C2 * ym1;
        double den = 1.0 + C3 * ym1;
        return Math.Pow(num / den, M2);
    }

    public static double PqNormalizedToNits(double e)
    {
        if (e <= 0.0) return 0.0;
        double ep = Math.Pow(Math.Min(e, 1.0), 1.0 / M2);
        double num = Math.Max(ep - C1, 0.0);
        double den = C2 - C3 * ep;
        if (den <= 0.0) return 10000.0;
        return 10000.0 * Math.Pow(num / den, 1.0 / M1);
    }

    public static void GetPrimaries(DvColorSpacePreset cs, out double rx, out double ry, out double gx, out double gy, out double bx, out double by)
    {
        if (cs == DvColorSpacePreset.Bt2020)
        {
            rx = 0.708; ry = 0.292;
            gx = 0.170; gy = 0.797;
            bx = 0.131; by = 0.046;
        }
        else
        {
            // DCI-P3 D65 (recommended for Samsung S90C QD-OLED LLDV)
            rx = 0.680; ry = 0.320;
            gx = 0.265; gy = 0.690;
            bx = 0.150; by = 0.060;
        }
    }

    public static byte[] EncodeV2(DisplayProfile profile)
    {
        if (profile == null) throw new ArgumentNullException(nameof(profile));

        // 5-bit Target Min PQ v2: pq = 20 * idx (idx 0..31)
        double minPq12 = NitsToPqNormalized(profile.MinNits) * 4095.0;
        int minIdx = Math.Clamp((int)Math.Round(minPq12 / 20.0), 0, 31);

        // 5-bit Target Max PQ v2: pq = 2055 + 65 * idx (idx 0..31)
        double maxPq12 = NitsToPqNormalized(profile.MaxNits) * 4095.0;
        int maxIdx = Math.Clamp((int)Math.Round((maxPq12 - 2055.0) / 65.0), 0, 31);

        GetPrimaries(profile.ColorSpace, out double rx, out double ry, out double gx, out double gy, out double bx, out double by);

        int gxCode = Math.Clamp((int)Math.Round(gx * 256.0), 0, 127);
        int gyCode = Math.Clamp((int)Math.Round((gy - 0.5) * 256.0), 0, 127);
        int rxCode = Math.Clamp((int)Math.Round((rx - 0.625) * 256.0), 0, 31);
        int ryCode = Math.Clamp((int)Math.Round((ry - 0.25) * 256.0), 0, 31);
        int bxCode = Math.Clamp((int)Math.Round((bx - 0.125) * 256.0), 0, 7);
        int byCode = Math.Clamp((int)Math.Round((by - 0.03125) * 256.0), 0, 7);

        int dmVer = Math.Clamp(profile.DmVersion, 0, 7);
        int bklMin = Math.Clamp(profile.BacklightMinLumaIdx, 0, 3);
        int iface = Math.Clamp((int)profile.InterfaceMode, 0, 3);
        int s444 = Math.Clamp(profile.Support444Mode, 0, 2);

        byte x0 = (byte)((2 << 5) | (dmVer << 2) | (profile.BacklightControl ? 0x02 : 0) | (profile.Yuv422_12Bit ? 0x01 : 0));
        byte x1 = (byte)((minIdx << 3) | (profile.GlobalDimming ? 0x04 : 0) | bklMin);
        byte x2 = (byte)((maxIdx << 3) | iface);
        byte x3 = (byte)((gxCode << 1) | ((s444 >> 1) & 0x01));
        byte x4 = (byte)((gyCode << 1) | (s444 & 0x01));
        byte x5 = (byte)((rxCode << 3) | bxCode);
        byte x6 = (byte)((ryCode << 3) | byCode);

        return new byte[]
        {
            HeaderTag,
            ExtendedTagVsvdb,
            DolbyOui0,
            DolbyOui1,
            DolbyOui2,
            x0, x1, x2, x3, x4, x5, x6
        };
    }

    public static DecodedVsvdbV2 DecodeV2(ReadOnlySpan<byte> vsvdb)
    {
        if (vsvdb.Length != VsvdbLength)
            throw new ArgumentException($"Expected {VsvdbLength}-byte VSVDB, got {vsvdb.Length}.");
        if (vsvdb[0] != HeaderTag || vsvdb[1] != ExtendedTagVsvdb ||
            vsvdb[2] != DolbyOui0 || vsvdb[3] != DolbyOui1 || vsvdb[4] != DolbyOui2)
            throw new ArgumentException("Invalid Dolby Vision VSVDB v2 header or OUI.");

        ReadOnlySpan<byte> x = vsvdb.Slice(5, 7);
        int version = (x[0] >> 5) & 0x07;
        if (version != 2)
            throw new ArgumentException($"Expected Dolby VSVDB version 2, got {version}.");

        int dmMajor = ((x[0] >> 2) & 0x07) + 2;
        bool backltCtrl = (x[0] & 0x02) != 0;
        bool yuv422 = (x[0] & 0x01) != 0;

        int minPq = 20 * (x[1] >> 3);
        bool globalDim = (x[1] & 0x04) != 0;
        int backltMinNits = 25 + (x[1] & 0x03) * 25;

        int maxPq = 2055 + 65 * (x[2] >> 3);
        var iface = (DvInterfaceMode)(x[2] & 0x03);

        int s444 = ((x[3] & 0x01) << 1) | (x[4] & 0x01);

        double gx = (x[3] >> 1) / 256.0;
        double gy = 0.5 + (x[4] >> 1) / 256.0;
        double rx = 0.625 + (x[5] >> 3) / 256.0;
        double bx = 0.125 + (x[5] & 0x07) / 256.0;
        double ry = 0.25 + (x[6] >> 3) / 256.0;
        double by = 0.03125 + (x[6] & 0x07) / 256.0;

        return new DecodedVsvdbV2(
            Version: version,
            DmVersionMajor: dmMajor,
            Yuv422_12Bit: yuv422,
            BacklightControl: backltCtrl,
            GlobalDimming: globalDim,
            BacklightMinLumaNits: backltMinNits,
            InterfaceMode: iface,
            Support444Mode: s444,
            TargetMinPq: minPq,
            TargetMinNits: PqNormalizedToNits(minPq / 4095.0),
            TargetMaxPq: maxPq,
            TargetMaxNits: PqNormalizedToNits(maxPq / 4095.0),
            Rx: rx,
            Ry: ry,
            Gx: gx,
            Gy: gy,
            Bx: bx,
            By: by);
    }

    /// <summary>
    /// Builds a 27-byte CTA-861.3 Static Metadata Type 1 DRM InfoFrame payload
    /// matching Samsung sdp_hdmi.ko a_info_frame_data[6].data[0..26] (Stage 2).
    /// Synchronized 1:1 with the DisplayProfile used for Block 2 VSVDB.
    /// </summary>
    public static byte[] BuildHdr10DrmInfoFrame27(DisplayProfile profile)
    {
        if (profile == null) throw new ArgumentNullException(nameof(profile));

        byte[] drm = new byte[27];
        drm[0] = 0x02; // EOTF = SMPTE ST.2084 (PQ)
        drm[1] = 0x00; // Static Metadata Descriptor ID = Type 1

        // CTA-861.3 display_primaries_x/y are in 0.00002 units (value * 50000)
        // Standard order: Primary 0 (Green), Primary 1 (Blue), Primary 2 (Red), White Point (D65)
        GetPrimaries(profile.ColorSpace, out double rx, out double ry, out double gx, out double gy, out double bx, out double by);
        ushort ToCtaCoord(double v) => (ushort)Math.Clamp((int)Math.Round(v * 50000.0), 0, 50000);

        BinaryPrimitives.WriteUInt16LittleEndian(drm.AsSpan(2, 2), ToCtaCoord(gx));
        BinaryPrimitives.WriteUInt16LittleEndian(drm.AsSpan(4, 2), ToCtaCoord(gy));
        BinaryPrimitives.WriteUInt16LittleEndian(drm.AsSpan(6, 2), ToCtaCoord(bx));
        BinaryPrimitives.WriteUInt16LittleEndian(drm.AsSpan(8, 2), ToCtaCoord(by));
        BinaryPrimitives.WriteUInt16LittleEndian(drm.AsSpan(10, 2), ToCtaCoord(rx));
        BinaryPrimitives.WriteUInt16LittleEndian(drm.AsSpan(12, 2), ToCtaCoord(ry));
        // D65 White Point (0.3127, 0.3290) -> 15635 (0x3D13), 16450 (0x4042)
        BinaryPrimitives.WriteUInt16LittleEndian(drm.AsSpan(14, 2), 15635);
        BinaryPrimitives.WriteUInt16LittleEndian(drm.AsSpan(16, 2), 16450);

        // MaxMDL in 1 cd/m^2 units; MinMDL in 0.0001 cd/m^2 units
        ushort maxMdl = (ushort)Math.Clamp((int)Math.Round(profile.MaxNits), 1, 10000);
        ushort minMdl = (ushort)Math.Clamp((int)Math.Round(profile.MinNits * 10000.0), 1, 65535);
        ushort maxCll = (ushort)Math.Clamp(profile.MaxCll, 0, 10000);
        ushort maxFall = (ushort)Math.Clamp(profile.MaxFall, 0, 10000);

        BinaryPrimitives.WriteUInt16LittleEndian(drm.AsSpan(18, 2), maxMdl);
        BinaryPrimitives.WriteUInt16LittleEndian(drm.AsSpan(20, 2), minMdl);
        BinaryPrimitives.WriteUInt16LittleEndian(drm.AsSpan(22, 2), maxCll);
        BinaryPrimitives.WriteUInt16LittleEndian(drm.AsSpan(24, 2), maxFall);
        drm[26] = 0x00;

        return drm;
    }
}
