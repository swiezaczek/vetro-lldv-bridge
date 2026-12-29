using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace LldvBridge;

/// <summary>
/// Prepares the embedded vldv_pq.ko (source: kmod/vldv_pq.c) for this TV: ports, peak and vermagic.
/// The module uses fixed PontusM registers, so anything but the exact layout it was written for is refused.
/// </summary>
public static class PqModule
{
    public const string Name = "vldv_pq";
    private const uint CfgMagic = 0x51504456;

    /// <summary>
    /// Peak in tens of nits, from the encoded VSVDB. The entry stores the peak in steps,
    /// and the source maps to the step, not to the preset's label (1000 -> 1037, 1300 -> 1387).
    /// </summary>
    public static uint PeakTens(ReadOnlySpan<byte> vsvdb) =>
        (uint)Math.Round(VsvdbCodec.DecodeV2(vsvdb).TargetMaxNits / 10.0);

    public static byte[] Build(SdpHdmiDiscoveryPlan plan, int[] targetPorts, int earcPort, ReadOnlySpan<byte> vsvdb)
    {
        if (!plan.Ok || plan.SocTopology != "pontusm-hrx" || plan.PortRegShift != 15 ||
            plan.VsifPb0RegOff != 0x11e4 || plan.VsifPb1RegOff != 0x11e8)
            throw new InvalidOperationException("pq-unsupported-soc");
        if (plan.ThisModuleSize != 0x200 || plan.ThisModuleNameOffset != 0xc ||
            plan.ThisModuleInitOffset != 0xd8 || plan.ThisModuleExitOffset != 0x1d8)
            throw new InvalidOperationException("pq-module-layout-mismatch");

        DrmKoHollower.ComputePhysicalPortMasks(targetPorts, earcPort, out uint portMask, out _);
        if (portMask == 0) throw new InvalidOperationException("no-target-ports");

        byte[] ko = ReadEmbedded();
        Span<byte> magic = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(magic, CfgMagic);
        int cfg = FindOnce(ko, magic);
        BinaryPrimitives.WriteUInt32LittleEndian(ko.AsSpan(cfg + 4, 4), portMask);
        BinaryPrimitives.WriteUInt32LittleEndian(ko.AsSpan(cfg + 8, 4), PeakTens(vsvdb));

        byte[] key = Encoding.ASCII.GetBytes("vermagic=");
        byte[] vermagic = Encoding.ASCII.GetBytes(plan.Vermagic);
        int at = FindOnce(ko, key) + key.Length;
        for (int i = 0; i <= vermagic.Length; i++) // the padding, plus one zero to end the string
            if (at + i >= ko.Length || ko[at + i] != 0) throw new InvalidOperationException("pq-vermagic-too-long");
        vermagic.CopyTo(ko, at);
        return ko;
    }

    private static int FindOnce(byte[] ko, ReadOnlySpan<byte> what)
    {
        int at = ko.AsSpan().IndexOf(what);
        if (at < 0 || ko.AsSpan(at + 1).IndexOf(what) >= 0) throw new InvalidOperationException("pq-template-invalid");
        return at;
    }

    private static byte[] ReadEmbedded()
    {
        using var s = typeof(PqModule).Assembly.GetManifestResourceStream("vldv_pq.ko")
            ?? throw new InvalidOperationException("pq-template-missing");
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }
}
