using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace LldvBridge;

public enum DrmHookMode
{
    Off = 0,
    AutoLldv = 1,
    ForceHdr10 = 2
}

public sealed record DrmKoOptions(
    DrmHookMode Mode,
    byte[] DrmInfoFrame27,
    int[] TargetPorts,
    int EarcPort = 3,
    int LatchMs = 1000);

/// <summary>
/// RAM-only Linux ARMv7 relocatable kernel module (vldv_drm.ko) synthesizer derived from donor cmac.ko layout.
/// Hooks sdp_hdmi_vidioc_g_ext_ctrls (INFO_FRAME_DRM == 6) and jumps strictly to the verified copy_to_user preamble
/// (never directly to arm_copy_to_user), scoped strictly to non-eARC HDMI ports with clean rmmod restoration.
/// </summary>
public static class DrmKoHollower
{
    public const string ModNameDrm = "vldv_drm";
    public const int DataSizeBytes = 0x54; // 84 bytes (4-byte aligned)

    // .data structure field offsets
    public const int OffHookedAddr = 0x00;
    public const int OffOrigInsn = 0x04;
    public const int OffPatchedInsn = 0x08;
    public const int OffCopyPreambleAddr = 0x0C;
    public const int OffMode = 0x10;
    public const int OffPortMask = 0x14;
    public const int OffEarcPhysPort = 0x18;
    public const int OffLatchMs = 0x1C;
    public const int OffLastDvJiffies = 0x20; // 4 x u32
    public const int OffLatchActive = 0x30;   // 4 x u8
    public const int OffDrmPayload = 0x34;    // 27 B + 1 B pad
    public const int OffSynthCount = 0x50;    // u32

    // ARMv7 condition codes
    private const uint EQ = 0x0;
    private const uint NE = 0x1;
    private const uint HI = 0x8;
    private const uint LS = 0x9;
    private const uint LT = 0xB;
    private const uint AL = 0xE;

    private sealed class TextReloc
    {
        public uint Offset;
        public byte RelType;
        public string SymName = "";
    }

    private sealed class LitEntry
    {
        public int InsnIndex;
        public int Rd;
        public uint Value;
        public string? SymName;
    }

    private sealed class BranchFixup
    {
        public int InsnIndex;
        public string Label = "";
        public uint Cond;
        public bool IsLink;
    }

    private sealed class ArmEmitter
    {
        private readonly List<uint> _words = new();
        private readonly Dictionary<string, int> _labels = new(StringComparer.Ordinal);
        private readonly List<BranchFixup> _fixups = new();
        private readonly List<LitEntry> _pendingLits = new();
        public List<TextReloc> Relocs { get; } = new();
        public List<(string Name, uint Offset, uint Size)> FunctionSymbols { get; } = new();

        public uint CurrentOffset => (uint)(_words.Count * 4);
        public void Label(string name) => _labels[name] = _words.Count;
        public void EmitWord(uint w) => _words.Add(w);

        public void Push(uint regMask) => EmitWord(0xE92D0000u | (regMask & 0xFFFFu));
        public void Pop(uint regMask, uint cond = AL) => EmitWord((cond << 28) | 0x08BD0000u | (regMask & 0xFFFFu));
        public void MovReg(int rd, int rm, uint cond = AL) => EmitWord((cond << 28) | 0x01A00000u | ((uint)rd << 12) | (uint)rm);
        public void MovImm(int rd, byte imm8, uint cond = AL) => EmitWord((cond << 28) | 0x03A00000u | ((uint)rd << 12) | imm8);
        public void MvnImm(int rd, byte imm8, uint cond = AL) => EmitWord((cond << 28) | 0x03E00000u | ((uint)rd << 12) | imm8);

        public void AddImm(int rd, int rn, byte imm8, int rotHalf = 0, uint cond = AL) =>
            EmitWord((cond << 28) | 0x02800000u | ((uint)rn << 16) | ((uint)rd << 12) | (((uint)rotHalf & 0xFu) << 8) | imm8);
        public void AddReg(int rd, int rn, int rm, uint cond = AL) =>
            EmitWord((cond << 28) | 0x00800000u | ((uint)rn << 16) | ((uint)rd << 12) | (uint)rm);
        public void AddRegLsl(int rd, int rn, int rm, int shiftImm, uint cond = AL) =>
            EmitWord((cond << 28) | 0x00800000u | ((uint)rn << 16) | ((uint)rd << 12) | (((uint)shiftImm & 31u) << 7) | (uint)rm);
        public void SubReg(int rd, int rn, int rm, uint cond = AL) =>
            EmitWord((cond << 28) | 0x00400000u | ((uint)rn << 16) | ((uint)rd << 12) | (uint)rm);

        public void AndImm(int rd, int rn, byte imm8, uint cond = AL) =>
            EmitWord((cond << 28) | 0x02000000u | ((uint)rn << 16) | ((uint)rd << 12) | imm8);
        public void AndReg(int rd, int rn, int rm, uint cond = AL) =>
            EmitWord((cond << 28) | 0x00000000u | ((uint)rn << 16) | ((uint)rd << 12) | (uint)rm);
        public void OrrImm(int rd, int rn, byte imm8, int rotHalf = 0, uint cond = AL) =>
            EmitWord((cond << 28) | 0x03800000u | ((uint)rn << 16) | ((uint)rd << 12) | (((uint)rotHalf & 0xFu) << 8) | imm8);
        public void OrrReg(int rd, int rn, int rm, int shiftImm = 0, int shiftType = 0, uint cond = AL) =>
            EmitWord((cond << 28) | 0x01800000u | ((uint)rn << 16) | ((uint)rd << 12) | (((uint)shiftImm & 31u) << 7) | (((uint)shiftType & 3u) << 5) | (uint)rm);
        public void BicImm(int rd, int rn, byte imm8, int rotHalf = 0, uint cond = AL) =>
            EmitWord((cond << 28) | 0x03C00000u | ((uint)rn << 16) | ((uint)rd << 12) | (((uint)rotHalf & 0xFu) << 8) | imm8);
        public void BicReg(int rd, int rn, int rm, uint cond = AL) =>
            EmitWord((cond << 28) | 0x01C00000u | ((uint)rn << 16) | ((uint)rd << 12) | (uint)rm);

        public void CmpImm(int rn, byte imm8, uint cond = AL) =>
            EmitWord((cond << 28) | 0x03500000u | ((uint)rn << 16) | imm8);
        public void CmpReg(int rn, int rm, uint cond = AL) =>
            EmitWord((cond << 28) | 0x01500000u | ((uint)rn << 16) | (uint)rm);
        public void TstReg(int rn, int rm, uint cond = AL) =>
            EmitWord((cond << 28) | 0x01100000u | ((uint)rn << 16) | (uint)rm);

        public void LslImm(int rd, int rm, int shift) =>
            EmitWord(0xE1A00000u | ((uint)rd << 12) | (((uint)shift & 31u) << 7) | (uint)rm);
        public void LsrImm(int rd, int rm, int shift) =>
            EmitWord(0xE1A00020u | ((uint)rd << 12) | (((uint)shift & 31u) << 7) | (uint)rm);
        public void AsrImm(int rd, int rm, int shift) =>
            EmitWord(0xE1A00040u | ((uint)rd << 12) | (((uint)shift & 31u) << 7) | (uint)rm);
        public void LslReg(int rd, int rm, int rs) =>
            EmitWord(0xE1A00010u | ((uint)rd << 12) | ((uint)rs << 8) | (uint)rm);

        public void LdrImm(int rd, int rn, int imm12) =>
            EmitWord(0xE5900000u | ((uint)rn << 16) | ((uint)rd << 12) | ((uint)imm12 & 0xFFFu));
        public void LdrNegImm(int rd, int rn, int negImm12) =>
            EmitWord(0xE5100000u | ((uint)rn << 16) | ((uint)rd << 12) | ((uint)negImm12 & 0xFFFu));
        public void StrImm(int rd, int rn, int imm12) =>
            EmitWord(0xE5800000u | ((uint)rn << 16) | ((uint)rd << 12) | ((uint)imm12 & 0xFFFu));
        public void LdrReg(int rd, int rn, int rm) =>
            EmitWord(0xE7900000u | ((uint)rn << 16) | ((uint)rd << 12) | (uint)rm);
        public void LdrRegLsl(int rd, int rn, int rm, int shiftImm) =>
            EmitWord(0xE7900000u | ((uint)rn << 16) | ((uint)rd << 12) | (((uint)shiftImm & 31u) << 7) | (uint)rm);
        public void StrRegLsl(int rd, int rn, int rm, int shiftImm) =>
            EmitWord(0xE7800000u | ((uint)rn << 16) | ((uint)rd << 12) | (((uint)shiftImm & 31u) << 7) | (uint)rm);
        public void LdrbImm(int rd, int rn, int imm12) =>
            EmitWord(0xE5D00000u | ((uint)rn << 16) | ((uint)rd << 12) | ((uint)imm12 & 0xFFFu));
        public void LdrbReg(int rd, int rn, int rm) =>
            EmitWord(0xE7D00000u | ((uint)rn << 16) | ((uint)rd << 12) | (uint)rm);
        public void StrbReg(int rd, int rn, int rm) =>
            EmitWord(0xE7C00000u | ((uint)rn << 16) | ((uint)rd << 12) | (uint)rm);

        public void DsbSy() => EmitWord(0xF57FF04Fu);
        public void BxLr(uint cond = AL) => EmitWord((cond << 28) | 0x012FFF1Eu);

        public void B(string label, uint cond = AL)
        {
            _fixups.Add(new BranchFixup { InsnIndex = _words.Count, Label = label, Cond = cond, IsLink = false });
            EmitWord(0);
        }

        public void BlExternal(string symName)
        {
            Relocs.Add(new TextReloc { Offset = CurrentOffset, RelType = KoElfConst.R_ARM_CALL, SymName = symName });
            EmitWord(0xEBFFFFFEu); // ARM BL with -2 word addend for R_ARM_CALL
        }

        public void LdrLitU32(int rd, uint value)
        {
            _pendingLits.Add(new LitEntry { InsnIndex = _words.Count, Rd = rd, Value = value });
            EmitWord(0);
        }

        public void LdrLitSym(int rd, string symName, uint addend = 0)
        {
            _pendingLits.Add(new LitEntry { InsnIndex = _words.Count, Rd = rd, Value = addend, SymName = symName });
            EmitWord(0);
        }

        public void FlushLiteralPool()
        {
            foreach (var lit in _pendingLits)
            {
                int poolWordIdx = _words.Count;
                int byteDelta = (poolWordIdx - (lit.InsnIndex + 2)) * 4;
                if (byteDelta < 0 || byteDelta > 4095)
                    throw new InvalidOperationException($"ARM literal pool out of range: {byteDelta}");
                _words[lit.InsnIndex] = 0xE59F0000u | ((uint)lit.Rd << 12) | (uint)byteDelta;
                if (lit.SymName != null)
                {
                    Relocs.Add(new TextReloc
                    {
                        Offset = (uint)(poolWordIdx * 4),
                        RelType = KoElfConst.R_ARM_ABS32,
                        SymName = lit.SymName
                    });
                }
                EmitWord(lit.Value);
            }
            _pendingLits.Clear();
        }

        public byte[] FinalizeBytes()
        {
            if (_pendingLits.Count > 0) FlushLiteralPool();
            foreach (var fx in _fixups)
            {
                if (!_labels.TryGetValue(fx.Label, out int targetIdx))
                    throw new InvalidOperationException("Unresolved ARM label: " + fx.Label);
                int wordDelta = targetIdx - (fx.InsnIndex + 2);
                if (wordDelta < -0x800000 || wordDelta > 0x7FFFFF)
                    throw new InvalidOperationException($"ARM branch out of range: {fx.Label}");
                uint op = fx.IsLink ? 0x0B000000u : 0x0A000000u;
                _words[fx.InsnIndex] = (fx.Cond << 28) | op | ((uint)wordDelta & 0x00FFFFFFu);
            }
            var bytes = new byte[_words.Count * 4];
            for (int i = 0; i < _words.Count; i++)
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4, 4), _words[i]);
            return bytes;
        }
    }

    /// <summary>
    /// Computes physical 4-bit port masks for both reversed (Samsung S90C PontusM: HDMI 1..4 -> Port[3..0])
    /// and direct (HDMI 1..4 -> Port[0..3]) wiring, ALWAYS excluding HDMI 3 and the configured eARC port.
    /// </summary>
    public static void ComputePhysicalPortMasks(int[]? targetPorts, int earcPort, out uint reversedMask, out uint directMask)
    {
        reversedMask = 0;
        directMask = 0;
        if (targetPorts == null) return;
        for (int i = 0; i < targetPorts.Length; i++)
        {
            int p = targetPorts[i];
            if (p < 1 || p > 4) continue;
            // Hard safety guard: NEVER allow HDMI 3 (eARC) or configured earcPort!
            if (p == 3 || p == earcPort) continue;
            reversedMask |= 1u << (4 - p); // HDMI 1->bit3, 2->bit2, 4->bit0 (HDMI 3->bit1 always 0)
            directMask |= 1u << (p - 1);   // HDMI 1->bit0, 2->bit1, 4->bit3 (HDMI 3->bit2 always 0)
        }
    }

    public static byte[] BuildDrmModule(SdpHdmiDiscoveryPlan plan, DrmKoOptions opts)
    {
        if (plan == null || !plan.Ok)
            throw new InvalidOperationException("Cannot build vldv_drm.ko from failed discovery plan: " + (plan?.FailClosedReason ?? "null"));
        if (opts == null)
            throw new ArgumentNullException(nameof(opts));
        if (opts.Mode == DrmHookMode.Off)
            throw new InvalidOperationException("Cannot build vldv_drm.ko when DrmHookMode is Off.");
        if (opts.DrmInfoFrame27 == null || opts.DrmInfoFrame27.Length != 27)
            throw new ArgumentException("DrmInfoFrame27 must be exactly 27 bytes.", nameof(opts));

        int earcPort = Math.Clamp(opts.EarcPort, 1, 4);
        ComputePhysicalPortMasks(opts.TargetPorts, earcPort, out uint reversedMask, out uint directMask);
        if (reversedMask == 0 || directMask == 0)
            throw new InvalidOperationException("No valid non-eARC target HDMI ports configured for Stage 2.");

        uint latchMs = (uint)Math.Clamp(opts.LatchMs, 200, 5000);
        uint defaultEarcPhys = (uint)(4 - earcPort); // S90C PontusM: HDMI 3 -> phys Port[1]

        var e = new ArmEmitter();

        // =========================================================================
        // 1. vldv_drm_handler — invoked via BL from sdp_hdmi_vidioc_g_ext_ctrls (0x088a4)
        // =========================================================================
        uint handlerOff = e.CurrentOffset;
        e.Label("vldv_drm_handler");

        // Fast-path passthrough for non-DRM infoframes (r1 != 6): 2 instructions, 0 stack/memory traffic
        e.EmitWord(plan.ExpectedHookInsn); // cmp r1, #6
        e.BxLr(NE);                        // bxne lr -> returns to 0x088a8 with NE flags intact!

        // Save r0..r12, lr (14 regs = 56 bytes, 8-byte AAPCS aligned; saved lr is at [sp, #52])
        e.Push(0x5FFFu);

        // Immediately load hrx_core_p = *(u32*)(hdmi + HrxCoreFieldOff) into r4 before touching any reg
        e.LdrImm(4, plan.HdmiStructReg, (int)plan.HrxCoreFieldOff);
        e.CmpImm(4, 0);
        e.B("drm_bail", EQ);

        // r10 = &.data
        e.LdrLitSym(10, ".data", 0);

        // Check active mode != 0
        e.LdrImm(0, 10, OffMode);
        e.CmpImm(0, 0);
        e.B("drm_bail", EQ);

        // Load port_num from [fp, #-PortNumFpNegOff] (e.g. [fp, #-0x60]) into r5
        e.LdrNegImm(5, 11, (int)plan.PortNumFpNegOff);
        e.CmpImm(5, 3);
        e.B("drm_bail", HI); // port_num > 3 -> bail

        // Hard ring-0 eARC port guard: NEVER synthesize on earc_phys_port
        e.LdrImm(0, 10, OffEarcPhysPort);
        e.CmpReg(5, 0);
        e.B("drm_bail", EQ);

        // Port bitmask check: (port_mask & (1 << port_num)) != 0
        e.LdrImm(0, 10, OffPortMask);
        e.MovImm(1, 1);
        e.LslReg(1, 1, 5);
        e.TstReg(0, 1);
        e.B("drm_bail", EQ);

        // Verify packet_size ([fp, #-PacketSizeFpNegOff]) == 27
        e.LdrNegImm(0, 11, (int)plan.PacketSizeFpNegOff);
        e.CmpImm(0, 27);
        e.B("drm_bail", NE);

        // Load port_off from [fp, #-PortOffFpNegOff] (e.g. [fp, #-0x64]) -> r7 = hrx_core_p + port_off
        e.LdrNegImm(6, 11, (int)plan.PortOffFpNegOff);
        e.AddReg(7, 4, 6);

        // Check is_state_normal != 0 (never synthesize HDR10 on unlocked / no-signal port;
        // in AutoLldv mode also clear per-port latch so signal drops cannot leave stale HDR10 latches)
        e.LdrLitU32(0, plan.IsStateNormalOff);
        e.LdrbReg(0, 7, 0);
        e.CmpImm(0, 0);
        e.B(opts.Mode == DrmHookMode.AutoLldv ? "drm_clear_latch_bail" : "drm_bail", EQ);

        if (opts.Mode == DrmHookMode.AutoLldv)
        {
            // Auto-LLDV: only synthesize when no_drm_info != 0 (do not override native HDR10 DRM InfoFrame;
            // also clear any prior LLDV latch when native HDR10 arrives)
            e.LdrLitU32(0, plan.NoDrmInfoOff);
            e.LdrbReg(0, 7, 0);
            e.CmpImm(0, 0);
            e.B("drm_clear_latch_bail", EQ);

            // Read Synopsys IP VSIF registers: hdmi_regs + (port_num << PortRegShift) + {VsifPb0RegOff, VsifPb1RegOff}
            e.LdrLitU32(0, plan.HdmiRegsOff);
            e.LdrReg(8, 4, 0); // r8 = hrx_core_p->hdmi_regs
            e.CmpImm(8, 0);
            e.B("drm_bail", EQ);

            e.AddRegLsl(8, 8, 5, plan.PortRegShift); // r8 = hdmi_regs + (port_num << 15)
            e.LdrLitU32(0, plan.VsifPb0RegOff);      // 0x11e4
            e.LdrReg(2, 8, 0);                       // r2 = PB0(crc) | PB1(OUI0)<<8 | PB2(OUI1)<<16 | PB3(OUI2)<<24
            e.DsbSy();
            e.LdrLitU32(0, plan.VsifPb1RegOff);      // 0x11e8
            e.LdrReg(3, 8, 0);                       // r3 = PB4 | PB5<<8 | ...
            e.DsbSy();

            // Check Dolby Vision VSIF OUI 00-D0-46 in bytes [1..3] => (pb0 & 0xFFFFFF00) == 0x00D04600
            e.BicImm(0, 2, 0xFF);
            e.LdrLitU32(1, 0x00D04600u);
            e.CmpReg(0, 1);
            e.B("drm_chk_latch", NE);

            // Check PB4[1:0] == 0b11 (Dolby_Vision_Signal == 1 && Low_Latency == 1)
            e.AndImm(0, 3, 0x03);
            e.CmpImm(0, 0x03);
            e.B("drm_chk_latch", NE);

            // LLDV VSIF detected: refresh per-port jiffies latch
            e.LdrLitSym(0, "jiffies");
            e.LdrImm(0, 0, 0);
            e.AddImm(1, 10, OffLastDvJiffies);
            e.StrRegLsl(0, 1, 5, 2); // last_dv_jiffies[port_num] = now
            e.AddImm(1, 10, OffLatchActive);
            e.MovImm(2, 1);
            e.StrbReg(2, 1, 5);      // latch_active[port_num] = 1
            e.B("drm_synth");

            // Interleaved VSIF (e.g., ALLM/QMS 0xC45DD8) -> hold HDR10 while within latch_ms (~1000 ms)
            e.Label("drm_chk_latch");
            e.AddImm(1, 10, OffLatchActive);
            e.LdrbReg(0, 1, 5);
            e.CmpImm(0, 0);
            e.B("drm_bail", EQ);

            e.LdrLitSym(0, "jiffies");
            e.LdrImm(0, 0, 0);
            e.AddImm(1, 10, OffLastDvJiffies);
            e.LdrRegLsl(2, 1, 5, 2); // last_dv_jiffies[port_num]
            e.SubReg(0, 0, 2);       // delta = now - last (wrap-safe unsigned 32-bit)
            e.BlExternal("jiffies_to_msecs"); // r0 = elapsed_ms (AAPCS preserves r4..r11, sp)
            e.LdrImm(1, 10, OffLatchMs);
            e.CmpReg(0, 1);
            e.B("drm_synth", LS);    // elapsed_ms <= latch_ms -> stay latched!

            // Latch expired (or signal dropped / native HDR10 arrived) -> clear flag and fall back to stock path
            e.Label("drm_clear_latch_bail");
            e.AddImm(1, 10, OffLatchActive);
            e.MovImm(2, 0);
            e.StrbReg(2, 1, 5);
            e.B("drm_bail");
        }
        // In ForceHdr10 mode, falls straight through to drm_synth even when no_drm_info == 0!

        // Synthesize 27-byte CTA-861.3 HDR10 DRM InfoFrame into a_info_frame_data[6].data[0..26]
        e.Label("drm_synth");
        e.LdrLitU32(0, plan.DrmDataOff); // 0x819c
        e.AddReg(0, 7, 0);               // dst = hrx_core_p + port_off + 0x819c
        e.AddImm(1, 10, OffDrmPayload);  // src = &state.drm_payload[0]
        e.MovImm(2, 0);
        e.Label("drm_copy_loop");
        e.LdrbReg(3, 1, 2);
        e.StrbReg(3, 0, 2);
        e.AddImm(2, 2, 1);
        e.CmpImm(2, 27);
        e.B("drm_copy_loop", LT);

        // Increment diagnostic counter
        e.LdrImm(0, 10, OffSynthCount);
        e.AddImm(0, 0, 1);
        e.StrImm(0, 10, OffSynthCount);

        // Jump safely to copy_to_user preamble (0x087f4, NEVER directly to arm_copy_to_user!)
        e.LdrImm(0, 10, OffCopyPreambleAddr);
        e.CmpImm(0, 0);
        e.B("drm_bail", EQ);
        e.StrImm(0, 13, 52); // overwrite saved lr slot on stack with copy_preamble_addr
        e.Pop(0x9FFFu);      // pop {r0-r12, pc} -> restores all regs & jumps to 0x087f4!

        // Clean passthrough to stock sdp_hdmi_vidioc_g_ext_ctrls
        e.Label("drm_bail");
        e.Pop(0x5FFFu);                    // pop {r0-r12, lr}
        e.EmitWord(plan.ExpectedHookInsn); // cmp r1, #6 -> exact CPSR flags for 0x088a8 bne
        e.BxLr();
        e.FlushLiteralPool();
        uint handlerEnd = e.CurrentOffset;
        e.FunctionSymbols.Add(("vldv_drm_handler", handlerOff, handlerEnd - handlerOff));

        // =========================================================================
        // 2. init_module — runtime guards (movw/movt, is_ocl, earc_port, insn guards) + BL patch
        // =========================================================================
        uint initOff = e.CurrentOffset;
        e.Label("init_module");
        e.Push(0x41F0u); // r4..r8, lr (24 B, 8-byte AAPCS aligned)

        // Resolve r8 = &anchor, r4 = hrx_core_p with runtime movw/movt opcode mask verification
        EmitResolveHrxFromAnchor(e, plan, dstHrxReg: 4, anchorSymOutReg: 8, failEinvalLabel: "init_fail_einval", failEnodevLabel: "init_fail_enodev");

        // Runtime One Connect guard: reject if hrx->str_platform_type.is_ocl != 0 (zero writes!)
        if (plan.HasIsOclGuard)
        {
            e.LdrbImm(0, 4, (int)plan.HrxIsOclOffset);
            e.CmpImm(0, 0);
            e.B("init_fail_enodev", NE);
        }

        // r7 = &.data
        e.LdrLitSym(7, ".data", 0);

        // Runtime live earc_port_on_board guard & physical port mask selection
        if (plan.HasEarcPortGuard)
        {
            e.LdrLitU32(0, plan.HrxEarcPortTotalOff);
            e.LdrReg(0, 4, 0); // r0 = earc_phys = *(u32*)(hrx_core_p + HrxEarcPortTotalOff)
            e.StrImm(0, 7, OffEarcPhysPort);

            // Pick reversedMask if earc_phys == (4 - earcPort) (S90C PontusM),
            // else directMask if earc_phys == (earcPort - 1), else reversedMask
            e.LdrLitU32(1, reversedMask);
            e.CmpImm(0, (byte)(4 - earcPort));
            e.B("init_mask_ready", EQ);
            e.CmpImm(0, (byte)(earcPort - 1));
            e.B("init_mask_ready", NE);
            e.LdrLitU32(1, directMask);

            e.Label("init_mask_ready");
            // Unconditionally clear bit (1 << earc_phys) if earc_phys <= 3
            e.CmpImm(0, 3);
            e.B("init_mask_store", HI);
            e.MovImm(2, 1);
            e.LslReg(2, 2, 0);
            e.BicReg(1, 1, 2);

            e.Label("init_mask_store");
            e.StrImm(1, 7, OffPortMask);
            e.CmpImm(1, 0);
            e.B("init_fail_einval", EQ);
        }

        // Compute sdp_base = r8 - AnchorSymOff
        e.LdrLitU32(0, plan.AnchorSymOff);
        e.SubReg(8, 8, 0); // r8 = sdp_base

        // Compute hook_addr (r4) and copy_preamble_addr (r6)
        e.LdrLitU32(0, plan.DrmHookOff);
        e.AddReg(4, 8, 0); // r4 = hook_addr (sdp_base + 0x088a4)
        e.LdrLitU32(0, plan.DrmCopyPreambleOff);
        e.AddReg(6, 8, 0); // r6 = copy_preamble_addr (sdp_base + 0x087f4)

        // Runtime instruction guard 1: verify *(u32*)hook_addr == ExpectedHookInsn
        e.LdrLitU32(5, plan.ExpectedHookInsn);
        e.LdrImm(0, 4, 0);
        e.CmpReg(0, 5);
        e.B("init_fail_einval", NE);

        // Runtime instruction guard 2: verify *(u32*)copy_preamble_addr == ExpectedCopyPreambleInsn
        e.LdrLitU32(1, plan.ExpectedCopyPreambleInsn);
        e.LdrImm(0, 6, 0);
        e.CmpReg(0, 1);
        e.B("init_fail_einval", NE);

        // Compute BL vldv_drm_handler relative branch instruction & verify signed 24-bit range
        e.LdrLitSym(2, ".text", handlerOff); // r2 = &vldv_drm_handler
        e.AddImm(0, 4, 8);
        e.SubReg(0, 2, 0);                   // r0 = handler - (hook_addr + 8)
        e.AsrImm(1, 0, 2);                   // r1 = delta >> 2
        e.LslImm(2, 1, 8);
        e.AsrImm(2, 2, 8);
        e.CmpReg(1, 2);
        e.B("init_bl_ok", EQ);
        e.MvnImm(0, 33);                     // -34 (-ERANGE)
        e.Pop(0x81F0u);

        e.Label("init_bl_ok");
        e.BicImm(1, 1, 0xFF, 4);             // r1 &= 0x00FFFFFF
        e.OrrImm(1, 1, 0xEB, 4);             // r1 = 0xEB000000 | imm24 (ARM BL)

        // Store hook metadata into .data BEFORE patching .text, with SMP DSB SY barrier so
        // all CPUs observe copy_preamble_addr / port_mask / earc_phys before the BL lands
        e.StrImm(4, 7, OffHookedAddr);
        e.StrImm(5, 7, OffOrigInsn);
        e.StrImm(1, 7, OffPatchedInsn);
        e.StrImm(6, 7, OffCopyPreambleAddr);
        e.DsbSy();

        e.MovReg(0, 4);                      // dst = hook_addr
        e.AddImm(1, 7, OffPatchedInsn);      // src = &state.patched_insn
        e.MovImm(2, 4);                      // len = 4
        e.BlExternal("probe_kernel_write");
        e.CmpImm(0, 0);
        e.B("init_write_ok", EQ);
        e.MovImm(1, 0);
        e.StrImm(1, 7, OffHookedAddr);       // clear hooked_addr on write failure
        e.Pop(0x81F0u);

        e.Label("init_write_ok");
        e.BlExternal("v7_flush_kern_cache_all");
        e.MovImm(0, 0);                      // return 0 -> stay resident
        e.Pop(0x81F0u);

        e.Label("init_fail_einval");
        e.MvnImm(0, 21);                     // -22 (-EINVAL) — zero writes!
        e.Pop(0x81F0u);

        e.Label("init_fail_enodev");
        e.MvnImm(0, 18);                     // -19 (-ENODEV) — One Connect or uninitialized hrx!
        e.Pop(0x81F0u);
        e.FlushLiteralPool();
        uint initEnd = e.CurrentOffset;
        e.FunctionSymbols.Add(("init_module", initOff, initEnd - initOff));

        // =========================================================================
        // 3. cleanup_module — atomic exact-instruction restore + I-cache flush + 50 ms drain
        // =========================================================================
        uint exitOff = e.CurrentOffset;
        e.Label("cleanup_module");
        e.Push(0x4070u); // r4, r5, r6, lr (16 B, 8-byte AAPCS aligned)
        e.LdrLitSym(4, ".data", 0);
        e.LdrImm(5, 4, OffHookedAddr);
        e.CmpImm(5, 0);
        e.Pop(0x8070u, EQ);
        e.LdrImm(0, 5, 0);                   // current insn at hooked_addr
        e.LdrImm(1, 4, OffPatchedInsn);      // expected patched_insn
        e.CmpReg(0, 1);
        e.Pop(0x8070u, NE);                  // do not touch if externally modified
        // Quiesce handler on all CPUs before restoring original instruction
        e.MovImm(0, 0);
        e.StrImm(0, 4, OffMode);
        e.DsbSy();
        e.MovReg(0, 5);
        e.AddImm(1, 4, OffOrigInsn);
        e.MovImm(2, 4);
        e.BlExternal("probe_kernel_write");
        e.BlExternal("v7_flush_kern_cache_all");
        e.MovImm(0, 0);
        e.StrImm(0, 4, OffHookedAddr);
        e.MovImm(0, 50);
        e.BlExternal("msleep");              // 50 ms drain barrier before module_free
        e.Pop(0x8070u);
        e.FlushLiteralPool();
        uint exitEnd = e.CurrentOffset;
        e.FunctionSymbols.Add(("cleanup_module", exitOff, exitEnd - exitOff));

        byte[] textBytes = e.FinalizeBytes();

        // Build initialized .data section (84 bytes)
        byte[] dataBytes = new byte[DataSizeBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(dataBytes.AsSpan(OffMode, 4), (uint)opts.Mode);
        BinaryPrimitives.WriteUInt32LittleEndian(dataBytes.AsSpan(OffPortMask, 4), reversedMask);
        BinaryPrimitives.WriteUInt32LittleEndian(dataBytes.AsSpan(OffEarcPhysPort, 4), defaultEarcPhys);
        BinaryPrimitives.WriteUInt32LittleEndian(dataBytes.AsSpan(OffLatchMs, 4), latchMs);
        Buffer.BlockCopy(opts.DrmInfoFrame27, 0, dataBytes, OffDrmPayload, 27);

        return AssembleRelocatableKo(
            plan: plan,
            modName: ModNameDrm,
            textBytes: textBytes,
            dataBytes: dataBytes,
            textRelocs: e.Relocs,
            funcSyms: e.FunctionSymbols);
    }

    private static void EmitResolveHrxFromAnchor(
        ArmEmitter e,
        SdpHdmiDiscoveryPlan plan,
        int dstHrxReg,
        int anchorSymOutReg,
        string failEinvalLabel,
        string failEnodevLabel)
    {
        e.LdrLitSym(anchorSymOutReg, plan.AnchorSymName);
        e.LdrImm(0, anchorSymOutReg, (int)plan.AnchorMovwRelOff);
        e.LdrImm(1, anchorSymOutReg, (int)plan.AnchorMovtRelOff);
        e.LdrLitU32(2, 0xFFF0F000u);
        e.AndReg(3, 0, 2);
        e.LdrLitU32(6, plan.AnchorMovwMaskPattern);
        e.CmpReg(3, 6);
        e.B(failEinvalLabel, NE);
        e.AndReg(3, 1, 2);
        e.LdrLitU32(6, plan.AnchorMovtMaskPattern);
        e.CmpReg(3, 6);
        e.B(failEinvalLabel, NE);

        e.LdrLitU32(2, 0x00000FFFu);
        e.LdrLitU32(3, 0x0000F000u);
        e.AndReg(7, 0, 2);
        e.LsrImm(0, 0, 4);
        e.AndReg(0, 0, 3);
        e.OrrReg(7, 7, 0);          // r7 = lo16
        e.AndReg(6, 1, 2);
        e.LsrImm(1, 1, 4);
        e.AndReg(1, 1, 3);
        e.OrrReg(6, 6, 1);          // r6 = hi16
        e.OrrReg(7, 7, 6, 16, 0);   // r7 = .LANCHOR0

        e.CmpImm(7, 0);
        e.B(failEnodevLabel, EQ);
        e.LdrImm(7, 7, (int)plan.AnchorFieldOffset); // drv = *(.LANCHOR0 + AnchorFieldOffset)
        e.CmpImm(7, 0);
        e.B(failEnodevLabel, EQ);

        uint[] hops = plan.HrxHops ?? Array.Empty<uint>();
        for (int i = 0; i < hops.Length; i++)
        {
            e.LdrImm(7, 7, (int)hops[i]);
            e.CmpImm(7, 0);
            e.B(failEnodevLabel, EQ);
        }

        if (dstHrxReg != 7)
            e.MovReg(dstHrxReg, 7);
    }

    private static byte[] AssembleRelocatableKo(
        SdpHdmiDiscoveryPlan plan,
        string modName,
        byte[] textBytes,
        byte[] dataBytes,
        List<TextReloc> textRelocs,
        List<(string Name, uint Offset, uint Size)> funcSyms)
    {
        const int SH_TEXT = 1;
        const int SH_DATA = 3;
        const int SH_THIS_MOD = 5;
        const int SH_SHSTRTAB = 9;
        const int SH_SYMTAB = 10;
        const int SH_STRTAB = 11;
        const int SH_COUNT = 12;

        byte[] modInfoBytes = Encoding.ASCII.GetBytes(
            $"license=GPL\0depends=\0intree=Y\0name={modName}\0vermagic={plan.Vermagic}\0");

        byte[] thisModBytes = new byte[plan.ThisModuleSize];
        byte[] nameAscii = Encoding.ASCII.GetBytes(modName);
        int maxName = Math.Min(nameAscii.Length, (int)(plan.ThisModuleSize - plan.ThisModuleNameOffset - 1));
        Array.Copy(nameAscii, 0, thisModBytes, (int)plan.ThisModuleNameOffset, maxName);

        var strTab = new List<byte> { 0 };
        uint AddStr(string s)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            uint off = (uint)strTab.Count;
            strTab.AddRange(Encoding.ASCII.GetBytes(s));
            strTab.Add(0);
            return off;
        }

        // Strictly STB_LOCAL before STB_GLOBAL per ELF spec & Linux kernel module loader
        var symEntries = new List<(uint NameOff, uint Val, uint Size, byte Info, byte Other, ushort Shndx)>();
        var symIndexByName = new Dictionary<string, int>(StringComparer.Ordinal);

        symEntries.Add((0, 0, 0, 0, 0, 0)); // [0] STN_UNDEF
        symIndexByName[".text"] = symEntries.Count;
        symEntries.Add((0, 0, 0, 0x03, 0, SH_TEXT)); // [1] STT_SECTION .text
        symIndexByName[".data"] = symEntries.Count;
        symEntries.Add((0, 0, 0, 0x03, 0, SH_DATA)); // [2] STT_SECTION .data

        foreach (var fs in funcSyms)
        {
            if (fs.Name == "init_module" || fs.Name == "cleanup_module") continue;
            symIndexByName[fs.Name] = symEntries.Count;
            symEntries.Add((AddStr(fs.Name), fs.Offset, fs.Size, 0x02 /* STB_LOCAL | STT_FUNC */, 0, SH_TEXT));
        }

        uint firstGlobal = (uint)symEntries.Count;

        symIndexByName["__this_module"] = symEntries.Count;
        symEntries.Add((AddStr("__this_module"), 0, plan.ThisModuleSize, 0x11 /* STB_GLOBAL | STT_OBJECT */, 0, SH_THIS_MOD));

        foreach (var fs in funcSyms)
        {
            if (fs.Name != "init_module" && fs.Name != "cleanup_module") continue;
            symIndexByName[fs.Name] = symEntries.Count;
            symEntries.Add((AddStr(fs.Name), fs.Offset, fs.Size, 0x12 /* STB_GLOBAL | STT_FUNC */, 0, SH_TEXT));
        }

        foreach (var r in textRelocs)
        {
            if (symIndexByName.ContainsKey(r.SymName)) continue;
            symIndexByName[r.SymName] = symEntries.Count;
            symEntries.Add((AddStr(r.SymName), 0, 0, 0x10 /* STB_GLOBAL | STT_NOTYPE */, 0, 0 /* SHN_UNDEF */));
        }

        byte[] relTextBytes = new byte[textRelocs.Count * 8];
        for (int i = 0; i < textRelocs.Count; i++)
        {
            var r = textRelocs[i];
            int sIdx = symIndexByName[r.SymName];
            BinaryPrimitives.WriteUInt32LittleEndian(relTextBytes.AsSpan(i * 8, 4), r.Offset);
            BinaryPrimitives.WriteUInt32LittleEndian(relTextBytes.AsSpan(i * 8 + 4, 4), ((uint)sIdx << 8) | r.RelType);
        }

        var tmRels = new (uint Off, int SymIdx)[]
        {
            (plan.ThisModuleInitOffset, symIndexByName["init_module"]),
            (plan.ThisModuleExitOffset, symIndexByName["cleanup_module"])
        };
        byte[] relThisModBytes = new byte[tmRels.Length * 8];
        for (int i = 0; i < tmRels.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(relThisModBytes.AsSpan(i * 8, 4), tmRels[i].Off);
            BinaryPrimitives.WriteUInt32LittleEndian(relThisModBytes.AsSpan(i * 8 + 4, 4), ((uint)tmRels[i].SymIdx << 8) | KoElfConst.R_ARM_ABS32);
        }

        byte[] symTabBytes = new byte[symEntries.Count * 16];
        for (int i = 0; i < symEntries.Count; i++)
        {
            var s = symEntries[i];
            int o = i * 16;
            BinaryPrimitives.WriteUInt32LittleEndian(symTabBytes.AsSpan(o, 4), s.NameOff);
            BinaryPrimitives.WriteUInt32LittleEndian(symTabBytes.AsSpan(o + 4, 4), s.Val);
            BinaryPrimitives.WriteUInt32LittleEndian(symTabBytes.AsSpan(o + 8, 4), s.Size);
            symTabBytes[o + 12] = s.Info;
            symTabBytes[o + 13] = s.Other;
            BinaryPrimitives.WriteUInt16LittleEndian(symTabBytes.AsSpan(o + 14, 2), s.Shndx);
        }
        byte[] strTabBytes = strTab.ToArray();

        string[] secNames =
        {
            "",
            ".text",
            ".rel.text",
            ".data",
            ".modinfo",
            ".gnu.linkonce.this_module",
            ".rel.gnu.linkonce.this_module",
            ".plt",
            ".init.plt",
            ".shstrtab",
            ".symtab",
            ".strtab"
        };
        var shStrTab = new List<byte> { 0 };
        uint[] secNameOffs = new uint[SH_COUNT];
        for (int i = 1; i < SH_COUNT; i++)
        {
            secNameOffs[i] = (uint)shStrTab.Count;
            shStrTab.AddRange(Encoding.ASCII.GetBytes(secNames[i]));
            shStrTab.Add(0);
        }
        byte[] shStrTabBytes = shStrTab.ToArray();

        byte[] pltBytes = { 0 };
        byte[] initPltBytes = { 0 };
        byte[][] payloads =
        {
            Array.Empty<byte>(),
            textBytes,
            relTextBytes,
            dataBytes,
            modInfoBytes,
            thisModBytes,
            relThisModBytes,
            pltBytes,
            initPltBytes,
            shStrTabBytes,
            symTabBytes,
            strTabBytes
        };
        uint[] aligns = { 0, 4, 4, 4, 1, 64, 4, 1, 1, 1, 4, 1 };

        var fileBuf = new List<byte>(4096);
        for (int i = 0; i < 52; i++) fileBuf.Add(0);

        uint[] secOffsets = new uint[SH_COUNT];
        for (int i = 1; i < SH_COUNT; i++)
        {
            uint al = Math.Max(1u, aligns[i]);
            while (((uint)fileBuf.Count % al) != 0) fileBuf.Add(0);
            secOffsets[i] = (uint)fileBuf.Count;
            fileBuf.AddRange(payloads[i]);
        }

        while ((fileBuf.Count % 4) != 0) fileBuf.Add(0);
        uint shOff = (uint)fileBuf.Count;

        uint[] types =
        {
            KoElfConst.SHT_NULL,
            KoElfConst.SHT_PROGBITS,
            KoElfConst.SHT_REL,
            KoElfConst.SHT_PROGBITS,
            KoElfConst.SHT_PROGBITS,
            KoElfConst.SHT_PROGBITS,
            KoElfConst.SHT_REL,
            KoElfConst.SHT_PROGBITS,
            KoElfConst.SHT_PROGBITS,
            KoElfConst.SHT_STRTAB,
            KoElfConst.SHT_SYMTAB,
            KoElfConst.SHT_STRTAB
        };
        uint[] flags = { 0, 0x6, 0x40, 0x3, 0x2, 0x3, 0x40, 0x3, 0x3, 0, 0, 0 };
        uint[] links = { 0, 0, SH_SYMTAB, 0, 0, 0, SH_SYMTAB, 0, 0, 0, SH_STRTAB, 0 };
        uint[] infos = { 0, 0, SH_TEXT, 0, 0, 0, SH_THIS_MOD, 0, 0, 0, firstGlobal, 0 };
        uint[] entSizes = { 0, 0, 8, 0, 0, 0, 8, 0, 0, 0, 16, 0 };

        byte[] shdr = new byte[40];
        for (int i = 0; i < SH_COUNT; i++)
        {
            Array.Clear(shdr, 0, 40);
            BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(0, 4), secNameOffs[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(4, 4), types[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(8, 4), flags[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(12, 4), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(16, 4), secOffsets[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(20, 4), (uint)payloads[i].Length);
            BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(24, 4), links[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(28, 4), infos[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(32, 4), aligns[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(36, 4), entSizes[i]);
            fileBuf.AddRange(shdr);
        }

        byte[] result = fileBuf.ToArray();
        result[0] = 0x7F; result[1] = (byte)'E'; result[2] = (byte)'L'; result[3] = (byte)'F';
        result[4] = 1; // ELFCLASS32
        result[5] = 1; // ELFDATA2LSB
        result[6] = 1; // EV_CURRENT
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(16, 2), KoElfConst.ET_REL);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(18, 2), KoElfConst.EM_ARM);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(20, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(32, 4), shOff);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(36, 4), 0x05000000u); // EF_ARM_EABI_VER5
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(40, 2), 52);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(46, 2), 40);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(48, 2), SH_COUNT);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(50, 2), SH_SHSTRTAB);
        return result;
    }
}
