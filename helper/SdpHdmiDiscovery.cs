using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace LldvBridge;

public sealed class SdpHdmiDiscoveryPlan
{
    public bool Ok { get; set; }
    public string FailClosedReason { get; set; } = "";
    public string FirmwareKey { get; set; } = "";
    public string Vermagic { get; set; } = "";
    public string CmacSha256 { get; set; } = "";
    public string SdpHdmiSha256 { get; set; } = "";
    public string SocTopology { get; set; } = "";

    // Donor cmac.ko struct module layout
    public uint ThisModuleSize { get; set; }
    public uint ThisModuleNameOffset { get; set; }
    public uint ThisModuleInitOffset { get; set; }
    public uint ThisModuleExitOffset { get; set; }

    // sdp_hdmi.ko exported .text anchor (for runtime address resolution + hrx_core_p chain)
    public string AnchorSymName { get; set; } = "tztv_hdmi_stc_earc_arc_loopback_ctrl";
    public uint AnchorSymOff { get; set; }
    public uint AnchorMovwRelOff { get; set; }
    public uint AnchorMovtRelOff { get; set; }
    public uint AnchorMovwMaskPattern { get; set; }
    public uint AnchorMovtMaskPattern { get; set; }
    public uint AnchorFieldOffset { get; set; }
    public uint[] HrxHops { get; set; } = Array.Empty<uint>();

    // Runtime One Connect & live eARC port guards
    public bool HasIsOclGuard { get; set; }
    public uint HrxIsOclOffset { get; set; }
    public bool HasEarcPortGuard { get; set; }
    public uint HrxEarcPortTotalOff { get; set; }

    // sdp_hdmi_vidioc_g_ext_ctrls INFO_FRAME_DRM (6) hook & safe copy_to_user preamble
    public uint GExtCtrlsFuncOff { get; set; }
    public uint GExtCtrlsFuncSize { get; set; }
    public uint DrmHookOff { get; set; }
    public uint ExpectedHookInsn { get; set; }
    public int InfoPacketReg { get; set; } = 1;
    public uint DrmCopyPreambleOff { get; set; }
    public uint ExpectedCopyPreambleInsn { get; set; }
    public uint ArmCopyToUserCallOff { get; set; }
    public int HdmiStructReg { get; set; } = 9;
    public uint HrxCoreFieldOff { get; set; }
    public uint PortNumFpNegOff { get; set; }
    public uint PortOffFpNegOff { get; set; }
    public uint PacketSizeFpNegOff { get; set; }
    public uint NoDrmInfoOff { get; set; }
    public uint IsStateNormalOff { get; set; }
    public uint DrmDataOff { get; set; }

    // Synopsys VSIF hardware register offsets discovered from hrx_get_infoframe
    public uint HdmiRegsOff { get; set; }
    public int PortRegShift { get; set; }
    public uint VsifPb0RegOff { get; set; }
    public uint VsifPb1RegOff { get; set; }
}

/// <summary>
/// Runtime ARMv7 ELF pattern discovery for Stage 2 HDR10 DRM InfoFrame synthesis.
/// Zero hardcoded firmware hashes; strictly fail-closed on pattern mismatch, One Connect, or unsupported arch/SoC.
/// </summary>
public static class SdpHdmiDiscovery
{
    private static readonly byte[] SymOcmPrefix = Encoding.ASCII.GetBytes("ocm_hdmi_");
    private static readonly byte[] SymAnchorExport = Encoding.ASCII.GetBytes("__ksymtab_tztv_hdmi_stc_earc_arc_loopback_ctrl");
    private static readonly byte[] SymAnchor = Encoding.ASCII.GetBytes("tztv_hdmi_stc_earc_arc_loopback_ctrl");
    private static readonly byte[] SymGExtCtrls = Encoding.ASCII.GetBytes("sdp_hdmi_vidioc_g_ext_ctrls");
    private static readonly byte[] SymHrxGetInfoframe = Encoding.ASCII.GetBytes("hrx_get_infoframe");
    private static readonly byte[] SymSwiHpd = Encoding.ASCII.GetBytes("sdp_swi_toggle_port_hpd_w_time");
    private static readonly byte[] SymEarctxSetState = Encoding.ASCII.GetBytes("sdp_hdmi_earctx_set_state");

    private readonly struct SymSpan
    {
        public readonly int Index;
        public readonly uint Value;
        public readonly uint Size;
        public SymSpan(int index, uint value, uint size) { Index = index; Value = value; Size = size; }
    }

    private delegate KoElfStreamReader? OpenReaderFn(out string error);

    public static SdpHdmiDiscoveryPlan DiscoverFromFiles(string cmacPath, string sdpHdmiPath, bool computeSha256 = true)
    {
        if (string.IsNullOrEmpty(cmacPath) || !File.Exists(cmacPath))
            return Fail("cmac-missing:file-not-found");
        if (string.IsNullOrEmpty(sdpHdmiPath) || !File.Exists(sdpHdmiPath))
            return Fail("sdp-hdmi-missing:file-not-found");

        return DiscoverCore(
            (out string err) => KoElfStreamReader.Open(cmacPath, computeSha256, out err),
            (out string err) => KoElfStreamReader.Open(sdpHdmiPath, computeSha256, out err));
    }

    public static SdpHdmiDiscoveryPlan DiscoverFromBytes(byte[] cmacBytes, byte[] sdpHdmiBytes, bool computeSha256 = true)
    {
        return DiscoverCore(
            (out string err) => KoElfStreamReader.OpenBytes(cmacBytes, computeSha256, out err),
            (out string err) => KoElfStreamReader.OpenBytes(sdpHdmiBytes, computeSha256, out err));
    }

    private static SdpHdmiDiscoveryPlan DiscoverCore(OpenReaderFn openCmac, OpenReaderFn openSdp)
    {
        var plan = new SdpHdmiDiscoveryPlan();

        // 1. Donor cmac.ko layout & vermagic
        using (var cmac = openCmac(out string cmacErr))
        {
            if (cmac == null) return Fail(MapOpenError("cmac-missing:", cmacErr));
            plan.CmacSha256 = cmac.Sha256;

            var modInfo = cmac.ParseModInfo();
            string? vermagic = GetModInfoValue(modInfo, "vermagic");
            if (string.IsNullOrWhiteSpace(vermagic))
                return Fail("cmac-no-vermagic");
            plan.Vermagic = vermagic;

            if (cmac.FindSection("__versions") != null)
                return Fail("cmac-modversions-unsupported");

            var thisModSec = cmac.FindSection(".gnu.linkonce.this_module");
            if (thisModSec == null || thisModSec.Size < 0x100 || thisModSec.Size > 0x1000)
                return Fail("cmac-no-this-module");
            plan.ThisModuleSize = thisModSec.Size;

            byte[] thisModBytes = cmac.ReadSectionBytes(thisModSec);
            string donorName = GetModInfoValue(modInfo, "name") ?? "cmac";
            int nameOff = FindAsciiString(thisModBytes, donorName);
            if (nameOff < 0)
                return Fail("cmac-this-module-name-not-found");
            plan.ThisModuleNameOffset = (uint)nameOff;

            uint initOff = uint.MaxValue;
            uint exitOff = uint.MaxValue;
            cmac.ScanRelocations(thisModSec.Index, (rOff, symIdx, relType) =>
            {
                if (relType != KoElfConst.R_ARM_ABS32) return;
                if (!cmac.ReadSymbolInfo(symIdx, out string sName, out _, out _)) return;
                if (string.Equals(sName, "init_module", StringComparison.Ordinal))
                    initOff = rOff;
                else if (string.Equals(sName, "cleanup_module", StringComparison.Ordinal))
                    exitOff = rOff;
            });
            if (initOff == uint.MaxValue || exitOff == uint.MaxValue ||
                initOff + 4 > thisModSec.Size || exitOff + 4 > thisModSec.Size)
                return Fail("cmac-this-module-relocs-missing");

            plan.ThisModuleInitOffset = initOff;
            plan.ThisModuleExitOffset = exitOff;
        }

        // 2. Target sdp_hdmi.ko One Connect guard + semantic ARMv7 pattern discovery
        using (var sdp = openSdp(out string sdpErr))
        {
            if (sdp == null) return Fail(MapOpenError("sdp-hdmi-missing:", sdpErr));
            plan.SdpHdmiSha256 = sdp.Sha256;

            var textSec = sdp.FindSection(".text");
            if (textSec == null)
                return Fail("sdp-no-text");
            int textIdx = textSec.Index;

            bool hasOcmPrefix = false;
            bool hasAnchorExport = false;
            SymSpan? anchorSym = null;
            SymSpan? gExtSym = null;
            SymSpan? getIfSym = null;
            SymSpan? swiHpdSym = null;
            SymSpan? earcSetStateSym = null;

            sdp.ScanSymbols((idx, nameBytes, val, sz, _, shndx) =>
            {
                if (nameBytes.IsEmpty) return;
                if (!hasOcmPrefix && nameBytes.StartsWith(SymOcmPrefix))
                {
                    hasOcmPrefix = true;
                    return;
                }
                if (nameBytes.SequenceEqual(SymAnchorExport)) { hasAnchorExport = true; return; }
                if (shndx == 0 || shndx != textIdx) return;

                if (anchorSym == null && nameBytes.SequenceEqual(SymAnchor))
                    anchorSym = new SymSpan(idx, val, sz);
                else if (gExtSym == null && nameBytes.SequenceEqual(SymGExtCtrls))
                    gExtSym = new SymSpan(idx, val, sz);
                else if (getIfSym == null && nameBytes.SequenceEqual(SymHrxGetInfoframe))
                    getIfSym = new SymSpan(idx, val, sz);
                else if (swiHpdSym == null && nameBytes.SequenceEqual(SymSwiHpd))
                    swiHpdSym = new SymSpan(idx, val, sz);
                else if (earcSetStateSym == null && nameBytes.SequenceEqual(SymEarctxSetState))
                    earcSetStateSym = new SymSpan(idx, val, sz);
            });

            if (hasOcmPrefix)
                return Fail("one-connect-unsupported");
            if (!hasAnchorExport || anchorSym == null || anchorSym.Value.Size < 0x20 ||
                (long)anchorSym.Value.Value + anchorSym.Value.Size > textSec.Size)
                return Fail("sdp-anchor-missing");
            if (gExtSym == null || gExtSym.Value.Size < 0x100 ||
                (long)gExtSym.Value.Value + gExtSym.Value.Size > textSec.Size)
                return Fail("sdp-g-ext-ctrls-missing");
            if (getIfSym == null || getIfSym.Value.Size < 0x200 ||
                (long)getIfSym.Value.Value + getIfSym.Value.Size > textSec.Size)
                return Fail("sdp-hrx-get-infoframe-missing");

            uint anchorStart = anchorSym.Value.Value, anchorLen = anchorSym.Value.Size;
            uint gExtStart = gExtSym.Value.Value, gExtLen = gExtSym.Value.Size;
            uint getIfStart = getIfSym.Value.Value, getIfLen = getIfSym.Value.Size;
            bool hasSwi = swiHpdSym != null && swiHpdSym.Value.Size >= 0x30 &&
                          (long)swiHpdSym.Value.Value + swiHpdSym.Value.Size <= textSec.Size;
            uint swiStart = hasSwi ? swiHpdSym!.Value.Value : 0u;
            uint swiLen = hasSwi ? Math.Min(swiHpdSym!.Value.Size, 0x80u) : 0u;
            bool hasSetState = earcSetStateSym != null && earcSetStateSym.Value.Size >= 0x80 &&
                               (long)earcSetStateSym.Value.Value + earcSetStateSym.Value.Size <= textSec.Size;
            uint ssStart = hasSetState ? earcSetStateSym!.Value.Value : 0u;
            uint ssLen = hasSetState ? Math.Min(earcSetStateSym!.Value.Size, 0x120u) : 0u;

            // Stream .rel.text keeping ONLY relocations inside our scoped target windows
            var scopedRawRels = new List<(uint Off, int SymIdx, byte RelType)>(64);
            sdp.ScanRelocations(textIdx, (rOff, symIdx, relType) =>
            {
                if (InWindow(rOff, anchorStart, anchorLen) ||
                    InWindow(rOff, gExtStart, gExtLen) ||
                    InWindow(rOff, getIfStart, getIfLen))
                {
                    scopedRawRels.Add((rOff, symIdx, relType));
                }
            });

            var relMap = new Dictionary<uint, KoRelocation>(scopedRawRels.Count);
            for (int i = 0; i < scopedRawRels.Count; i++)
            {
                var rr = scopedRawRels[i];
                sdp.ReadSymbolInfo(rr.SymIdx, out string sName, out ushort sShndx, out uint sVal);
                relMap[rr.Off] = new KoRelocation
                {
                    Offset = rr.Off,
                    SymIndex = rr.SymIdx,
                    RelType = rr.RelType,
                    SymName = sName,
                    SymShndx = sShndx,
                    SymValue = sVal
                };
            }

            // 2a. Analyze exported anchor (tztv_hdmi_stc_earc_arc_loopback_ctrl) for hrx_core_p pointer chain
            plan.AnchorSymOff = anchorStart;
            byte[] anchorBytes = sdp.ReadSlice(textSec, anchorStart, anchorLen);
            if (!TryAnalyzeAnchorLoopback(anchorBytes, anchorStart, anchorLen, relMap,
                    out uint movwRel, out uint movtRel, out uint movwMask, out uint movtMask,
                    out uint anchorFieldOff, out uint[] hrxHops))
            {
                return Fail("sdp-anchor-pattern-mismatch");
            }
            plan.AnchorMovwRelOff = movwRel;
            plan.AnchorMovtRelOff = movtRel;
            plan.AnchorMovwMaskPattern = movwMask;
            plan.AnchorMovtMaskPattern = movtMask;
            plan.AnchorFieldOffset = anchorFieldOff;
            plan.HrxHops = hrxHops;
            plan.SocTopology = hrxHops.Length == 1 ? "pontusm-hrx" : (hrxHops.Length == 0 ? "direct-hrx" : $"multi-hop-{hrxHops.Length}");

            // 2b. Optional runtime guards (is_ocl and earc_port_on_board)
            if (hasSwi)
            {
                byte[] swiBytes = sdp.ReadSlice(textSec, swiStart, swiLen);
                if (TryFindIsOclOffset(swiBytes, out uint isOclOff))
                {
                    plan.HasIsOclGuard = true;
                    plan.HrxIsOclOffset = isOclOff;
                }
            }
            if (hasSetState)
            {
                byte[] ssBytes = sdp.ReadSlice(textSec, ssStart, ssLen);
                if (TryFindEarcPortOffset(ssBytes, out uint earcPortOff))
                {
                    plan.HasEarcPortGuard = true;
                    plan.HrxEarcPortTotalOff = earcPortOff;
                }
            }

            // 2c. Analyze sdp_hdmi_vidioc_g_ext_ctrls for INFO_FRAME_DRM hook & safe copy_to_user preamble
            plan.GExtCtrlsFuncOff = gExtStart;
            plan.GExtCtrlsFuncSize = gExtLen;
            byte[] gExtBytes = sdp.ReadSlice(textSec, gExtStart, gExtLen);
            if (!TryAnalyzeGExtCtrlsDrm(gExtBytes, gExtStart, relMap, plan, out string gExtErr))
                return Fail(gExtErr);

            // 2d. Analyze hrx_get_infoframe for Synopsys VSIF register offsets (hdmi_regs, port shift, PB0/PB1)
            byte[] getIfBytes = sdp.ReadSlice(textSec, getIfStart, getIfLen);
            if (!TryAnalyzeVsifRegs(getIfBytes, getIfStart, plan, out string vsifErr))
                return Fail(vsifErr);
        }

        // Final cross-checks (fail-closed)
        if (plan.DrmCopyPreambleOff >= plan.ArmCopyToUserCallOff ||
            plan.DrmCopyPreambleOff == plan.DrmHookOff ||
            plan.DrmDataOff == 0 ||
            plan.NoDrmInfoOff == 0 ||
            plan.IsStateNormalOff == 0 ||
            plan.HdmiRegsOff == 0 ||
            plan.VsifPb1RegOff != plan.VsifPb0RegOff + 4)
        {
            return Fail("sdp-discovery-invariant-failed");
        }

        plan.FirmwareKey = BuildFirmwareKey(plan.Vermagic, plan.SdpHdmiSha256);
        plan.Ok = true;
        return plan;
    }

    private static bool TryAnalyzeGExtCtrlsDrm(
        ReadOnlySpan<byte> text,
        uint funcOff,
        Dictionary<uint, KoRelocation> relMap,
        SdpHdmiDiscoveryPlan plan,
        out string error)
    {
        error = "";
        uint funcLen = (uint)text.Length;

        // 1. Locate `bl hrx_get_infoframe`
        uint hrxGetCallOff = uint.MaxValue;
        for (uint rel = 0; rel + 4 <= funcLen; rel += 4)
        {
            uint abs = funcOff + rel;
            if (relMap.TryGetValue(abs, out var r) &&
                r.RelType == KoElfConst.R_ARM_CALL &&
                string.Equals(r.SymName, "hrx_get_infoframe", StringComparison.Ordinal))
            {
                hrxGetCallOff = abs;
                break;
            }
        }
        if (hrxGetCallOff == uint.MaxValue)
        {
            error = "sdp-hrx-get-infoframe-call-not-found";
            return false;
        }

        // 2. Safe copy_to_user preamble MUST be immediately after `bl hrx_get_infoframe`
        uint copyPreambleOff = hrxGetCallOff + 4;
        if (copyPreambleOff + 8 > funcOff + funcLen || relMap.ContainsKey(copyPreambleOff))
        {
            error = "sdp-copy-preamble-out-of-range";
            return false;
        }
        uint preambleInsn0 = ReadU32(text, copyPreambleOff - funcOff);
        uint preambleInsn1 = ReadU32(text, copyPreambleOff + 4 - funcOff);

        // Expect `ldr r2, [fp, #-imm]` (packet_size) followed by `ldr r0, [r7, #imm]` (ctrl->string)
        if (!TryDecodeArmLdrImmNeg(preambleInsn0, out int preRd0, out int preRn0, out uint pktSizeFpNeg) ||
            preRd0 != 2 || preRn0 != 11 || pktSizeFpNeg == 0 || pktSizeFpNeg > 0x200)
        {
            error = "sdp-copy-preamble-mismatch";
            return false;
        }
        if (!TryDecodeArmLdrImmPos(preambleInsn1, out int preRd1, out int preRn1, out uint ctrlStrOff) ||
            preRd1 != 0 || preRn1 < 4 || preRn1 > 10 || ctrlStrOff > 0x40)
        {
            error = "sdp-copy-preamble-ctrl-mismatch";
            return false;
        }

        // 3. Locate `bl arm_copy_to_user` strictly AFTER copyPreambleOff (never jump directly here!)
        uint armCopyCallOff = uint.MaxValue;
        uint copySearchEnd = Math.Min(funcOff + funcLen, copyPreambleOff + 0x140);
        for (uint abs = copyPreambleOff + 8; abs + 4 <= copySearchEnd; abs += 4)
        {
            if (relMap.TryGetValue(abs, out var r) &&
                r.RelType == KoElfConst.R_ARM_CALL &&
                string.Equals(r.SymName, "arm_copy_to_user", StringComparison.Ordinal))
            {
                armCopyCallOff = abs;
                break;
            }
        }
        if (armCopyCallOff == uint.MaxValue || armCopyCallOff <= copyPreambleOff + 16)
        {
            error = "sdp-arm-copy-to-user-not-found";
            return false;
        }

        // 4. Extract a_info_frame_data[0].data base offset + per-entry stride (36 B -> [6] = +0xD8) before arm_copy_to_user.
        //    Bound the scan to the arm_copy_to_user basic block (stop at any preceding branch) and accumulate ONLY
        //    `add dataOffReg, dataOffReg, #imm` on the exact register produced by `add dataOffReg, portOffReg, mul9Reg, lsl #2`.
        uint copyWinStart = armCopyCallOff >= funcOff + 0x28 ? armCopyCallOff - 0x28 : funcOff;
        for (uint abs = armCopyCallOff - 4; abs >= copyWinStart; abs -= 4)
        {
            uint insn = ReadU32(text, abs - funcOff);
            if ((insn & 0x0E000000u) == 0x0A000000u || (insn & 0x0FFFFFF0u) == 0x012FFF10u)
            {
                copyWinStart = abs + 4;
                break;
            }
            if (abs == copyWinStart) break;
        }

        uint infoDataBaseOff = 0;
        int mul9Reg = -1;
        int dataOffReg = -1;
        int copyHdmiReg = -1;
        uint copyHrxFieldOff = 0;
        for (uint abs = copyWinStart; abs < armCopyCallOff; abs += 4)
        {
            uint insn = ReadU32(text, abs - funcOff);
            if ((insn & 0xFFF00FF0u) == 0xE0800180u) // add rX, rY, rZ, lsl #3 (x * 9)
            {
                int rn = (int)((insn >> 16) & 0xFu);
                int rd = (int)((insn >> 12) & 0xFu);
                int rm = (int)(insn & 0xFu);
                if (rn == rm) mul9Reg = rd;
            }
            else if (mul9Reg >= 0 && (insn & 0xFFF00FF0u) == 0xE0800100u) // add rX, rY, rZ, lsl #2 (x * 4 -> total * 36)
            {
                int rd = (int)((insn >> 12) & 0xFu);
                int rm = (int)(insn & 0xFu);
                if (rm == mul9Reg) dataOffReg = rd;
            }
            else if (dataOffReg >= 0 &&
                     TryDecodeArmAddImm(insn, out int aRd, out int aRn, out uint aImm) &&
                     aRd == dataOffReg && aRn == dataOffReg && aRd != 13)
            {
                infoDataBaseOff += aImm;
            }
            else if (TryDecodeArmLdrImmPos(insn, out int lRd, out int lRn, out uint lImm) &&
                     lRd == 1 && lRn >= 4 && lRn <= 10 && lImm >= 0x100 && lImm < 0x1000)
            {
                copyHdmiReg = lRn;
                copyHrxFieldOff = lImm;
            }
        }
        if (infoDataBaseOff < 0x1000u || infoDataBaseOff >= 0x10000u || mul9Reg < 0 || dataOffReg < 0 || copyHdmiReg < 0)
        {
            error = "sdp-drm-data-offset-mismatch";
            return false;
        }
        uint drmDataOff = infoDataBaseOff + 6u * 36u; // INFO_FRAME_DRM == 6, sizeof(hdmi_info_frame) == 36

        // 5. Scan backward from `bl hrx_get_infoframe` to discover port_num fp slot, port_off fp slot,
        //    hdmi->hrx_core_p field offset, and is_state_normal offset (binding portOffFpNeg to the actual add+ldrb pair)
        uint portNumFpNeg = 0;
        uint portOffFpNeg = 0;
        int hdmiReg = -1;
        uint hrxFieldOff = 0;
        int hrxValReg = -1;
        int stateSumReg = -1;
        int stateOffReg = -1;
        int portOffCandidateReg = -1;
        uint isStateNormalOff = 0;
        uint backStart = hrxGetCallOff >= funcOff + 0x40 ? hrxGetCallOff - 0x40 : funcOff;
        for (uint abs = hrxGetCallOff - 4; abs >= backStart; abs -= 4)
        {
            uint insn = ReadU32(text, abs - funcOff);
            if (portNumFpNeg == 0 &&
                TryDecodeArmLdrImmNeg(insn, out int pnRd, out int pnRn, out uint pnOff) &&
                pnRd == 2 && pnRn == 11 && pnOff > 0 && pnOff <= 0x200)
            {
                portNumFpNeg = pnOff;
            }
            else if (stateSumReg < 0 && (insn & 0xFFF00FF0u) == 0xE7D00000u) // ldrb rD, [rSum, rOff]
            {
                stateSumReg = (int)((insn >> 16) & 0xFu);
                stateOffReg = (int)(insn & 0xFu);
            }
            else if (stateSumReg >= 0 && portOffCandidateReg < 0 && (insn & 0xFFF00FF0u) == 0xE0800000u) // add rSum, rA, rB
            {
                int aRd = (int)((insn >> 12) & 0xFu);
                int aRn = (int)((insn >> 16) & 0xFu);
                int aRm = (int)(insn & 0xFu);
                if (aRd == stateSumReg)
                {
                    // Remember both operands; whichever is not hrxValReg is portOffCandidateReg
                    portOffCandidateReg = (aRn << 4) | aRm;
                }
            }
            else if (hdmiReg < 0 &&
                     TryDecodeArmLdrImmPos(insn, out int hrRd, out int hrRn, out uint hrOff) &&
                     hrRn == copyHdmiReg && hrOff == copyHrxFieldOff)
            {
                hdmiReg = hrRn;
                hrxFieldOff = hrOff;
                hrxValReg = hrRd;
            }
            else if (TryDecodeArmMovw(insn, out int mwRd, out uint movwImm) && movwImm >= 0x8000 && movwImm <= 0x87EF)
            {
                if (isStateNormalOff == 0 && (stateOffReg < 0 || mwRd == stateOffReg))
                    isStateNormalOff = movwImm;
            }
            else if (portOffFpNeg == 0 &&
                     TryDecodeArmLdrImmNeg(insn, out int poRd, out int poRn, out uint poOff) &&
                     poRn == 11 && poOff != portNumFpNeg && poOff != pktSizeFpNeg && poOff > 0 && poOff <= 0x200)
            {
                bool matchesAdd = portOffCandidateReg < 0 ||
                                  poRd == ((portOffCandidateReg >> 4) & 0xFu) ||
                                  poRd == (portOffCandidateReg & 0xFu);
                if (matchesAdd && poRd != hrxValReg)
                    portOffFpNeg = poOff;
            }
            if (abs == backStart) break;
        }

        if (portNumFpNeg == 0 || portOffFpNeg == 0 || hdmiReg < 0 || isStateNormalOff == 0)
        {
            error = "sdp-state-normal-pattern-mismatch";
            return false;
        }

        // 6. Locate INFO_FRAME_DRM (6) hook block:
        //    cmp rX, #6
        //    bne <common_path near hrxGetCallOff>
        //    movw rY, #<no_drm_info_off>   (and ldr rZ, [hdmiReg, #hrxFieldOff] in either order)
        //    b <no_info_check near hrxGetCallOff>
        uint hookOff = uint.MaxValue;
        uint hookInsn = 0;
        int infoPktReg = -1;
        uint noDrmInfoOff = 0;
        int matches = 0;

        for (uint rel = 0; rel + 20 <= funcLen; rel += 4)
        {
            uint abs = funcOff + rel;
            if (relMap.ContainsKey(abs) || relMap.ContainsKey(abs + 8) || relMap.ContainsKey(abs + 12)) continue;
            uint w0 = ReadU32(text, rel);
            // cmp rX, #6 (AL condition, S=1): 0xE35X0006
            if ((w0 & 0xFFF0FFFFu) != 0xE3500006u) continue;
            int cmpReg = (int)((w0 >> 16) & 0xFu);
            if (cmpReg > 12) continue;

            uint w1 = ReadU32(text, rel + 4);
            // bne <target>
            if (!TryDecodeArmBranch(w1, abs + 4, out uint cond1, out uint target1) || cond1 != 0x1u)
                continue;
            if (target1 < funcOff || target1 > hrxGetCallOff || (hrxGetCallOff - target1) > 0x50u)
                continue;

            uint w2 = ReadU32(text, rel + 8);
            uint w3 = ReadU32(text, rel + 12);
            uint w4 = ReadU32(text, rel + 16);

            // b <no_info_check>
            if (!TryDecodeArmBranch(w4, abs + 16, out uint cond4, out uint target4) || cond4 != 0xEu)
                continue;
            if (target4 < funcOff || target4 > hrxGetCallOff || (hrxGetCallOff - target4) > 0x70u)
                continue;

            // Verify target4 begins by loading port_off ([fp, #-portOffFpNeg]) for no_drm_info lookup
            uint t4Insn = ReadU32(text, target4 - funcOff);
            if (!TryDecodeArmLdrImmNeg(t4Insn, out _, out int t4Rn, out uint t4Off) ||
                t4Rn != 11 || t4Off != portOffFpNeg)
                continue;

            uint foundNoDrm = 0;
            bool foundHrxLoad = false;
            foreach (uint wi in new[] { w2, w3 })
            {
                if (TryDecodeArmMovw(wi, out _, out uint mi) && mi >= 0x8000 && mi <= 0x87EF)
                    foundNoDrm = mi;
                else if (TryDecodeArmLdrImmPos(wi, out _, out int lrn, out uint loff) &&
                         lrn == hdmiReg && loff == hrxFieldOff)
                    foundHrxLoad = true;
            }
            if (foundNoDrm == 0 || !foundHrxLoad || foundNoDrm == isStateNormalOff)
                continue;

            matches++;
            hookOff = abs;
            hookInsn = w0;
            infoPktReg = cmpReg;
            noDrmInfoOff = foundNoDrm;
        }

        if (matches != 1 || hookOff == uint.MaxValue)
        {
            error = matches == 0 ? "sdp-drm-hook-site-mismatch" : "sdp-drm-hook-site-ambiguous";
            return false;
        }

        plan.DrmHookOff = hookOff;
        plan.ExpectedHookInsn = hookInsn;
        plan.InfoPacketReg = infoPktReg;
        plan.DrmCopyPreambleOff = copyPreambleOff;
        plan.ExpectedCopyPreambleInsn = preambleInsn0;
        plan.ArmCopyToUserCallOff = armCopyCallOff;
        plan.HdmiStructReg = hdmiReg;
        plan.HrxCoreFieldOff = hrxFieldOff;
        plan.PortNumFpNegOff = portNumFpNeg;
        plan.PortOffFpNegOff = portOffFpNeg;
        plan.PacketSizeFpNegOff = pktSizeFpNeg;
        plan.NoDrmInfoOff = noDrmInfoOff;
        plan.IsStateNormalOff = isStateNormalOff;
        plan.DrmDataOff = drmDataOff;
        return true;
    }

    private static bool TryAnalyzeVsifRegs(
        ReadOnlySpan<byte> text,
        uint funcOff,
        SdpHdmiDiscoveryPlan plan,
        out string error)
    {
        error = "";
        uint funcLen = (uint)text.Length;

        // Locate HDR10+ OUI compare (0x90848b00) or HDMI Forum 2.1 VSIF OUI compare (0xc45dd800) inside hrx_get_infoframe.
        // Immediately preceding it is the Synopsys IP VSIF PB0 read:
        //   add rBase, rHrx, #0x22000
        //   lsl rPortShift, rPort, #15
        //   ldr rRegs, [rBase, #0xe04]
        //   orr rOff, rPortShift, #0x11c0
        //   orr rOff, rOff, #0x24         (=> 0x11e4)
        // Followed shortly after by `movw rX, #0x11e8` (PB1 loop).
        for (uint rel = 0; rel + 4 <= funcLen; rel += 4)
        {
            uint w = ReadU32(text, rel);
            // Match `movt rX, #0x9084` (HDR10+ OUI high16) or `movt rX, #0xc45d` (HF-VSIF OUI high16)
            if (!TryDecodeArmMovt(w, out int movtRd, out uint hi16) || (hi16 != 0x9084u && hi16 != 0xC45Du))
                continue;

            // Verify matching low16 (`0x8b00` or `0xd800`) within 3 instructions prior
            bool lowMatched = false;
            uint expectedLo = hi16 == 0x9084u ? 0x8B00u : 0xD800u;
            uint backLoStart = rel >= 12 ? rel - 12 : 0;
            for (uint p = backLoStart; p < rel; p += 4)
            {
                uint pw = ReadU32(text, p);
                if ((TryDecodeArmMovImm(pw, out int mrd, out uint mimm) || TryDecodeArmMovw(pw, out mrd, out mimm)) &&
                    mrd == movtRd && mimm == expectedLo)
                {
                    lowMatched = true;
                    break;
                }
            }
            if (!lowMatched) continue;

            // Scan backward up to 24 instructions for hdmi_regs base, port shift, and PB0 offset
            uint scanStart = rel >= 96 ? rel - 96 : 0;
            uint addBaseImm = 0;
            int addBaseReg = -1;
            uint regsFieldImm = 0;
            int portShift = -1;
            int portShiftReg = -1;
            uint pb0Off = 0;
            int pb0Reg = -1;

            for (uint p = scanStart; p < rel; p += 4)
            {
                uint pw = ReadU32(text, p);
                if (TryDecodeArmAddImm(pw, out int aRd, out int aRn, out uint aImm) &&
                    aImm >= 0x10000u && aImm <= 0x40000u && aRn != 13)
                {
                    addBaseReg = aRd;
                    addBaseImm = aImm;
                }
                else if (addBaseReg >= 0 &&
                         TryDecodeArmLdrImmPos(pw, out _, out int lRn, out uint lImm) &&
                         lRn == addBaseReg && lImm >= 0x100u && lImm < 0x1000u)
                {
                    regsFieldImm = lImm;
                }
                else if (TryDecodeArmLslImm(pw, out int sRd, out _, out int sh) && sh >= 12 && sh <= 18)
                {
                    portShiftReg = sRd;
                    portShift = sh;
                }
                else if (portShiftReg >= 0 && TryDecodeArmOrrImm(pw, out int oRd, out int oRn, out uint oImm))
                {
                    if (oRn == portShiftReg)
                    {
                        pb0Reg = oRd;
                        pb0Off = oImm;
                    }
                    else if (pb0Reg >= 0 && oRn == pb0Reg && oRd == pb0Reg)
                    {
                        pb0Off |= oImm;
                    }
                }
                else if (pb0Reg < 0 && TryDecodeArmMovw(pw, out int mwRd, out uint mwImm) && mwImm >= 0x1000u && mwImm <= 0x1FF0u)
                {
                    pb0Reg = mwRd;
                    pb0Off = mwImm;
                }
            }

            if (addBaseImm == 0 || regsFieldImm == 0 || portShift < 0 || pb0Off == 0)
                continue;

            // Scan forward up to 96 instructions for PB1 = pb0Off + 4
            uint pb1Expected = pb0Off + 4;
            uint fwdEnd = Math.Min(funcLen, rel + 384);
            bool foundPb1 = false;
            for (uint p = rel + 4; p + 4 <= fwdEnd; p += 4)
            {
                uint pw = ReadU32(text, p);
                if (TryDecodeArmMovw(pw, out _, out uint mwImm) && mwImm == pb1Expected)
                {
                    foundPb1 = true;
                    break;
                }
            }

            if (!foundPb1) continue;

            plan.HdmiRegsOff = addBaseImm + regsFieldImm;
            plan.PortRegShift = portShift;
            plan.VsifPb0RegOff = pb0Off;
            plan.VsifPb1RegOff = pb1Expected;
            return true;
        }

        error = "sdp-vsif-regs-mismatch";
        return false;
    }

    private static bool TryFindIsOclOffset(ReadOnlySpan<byte> swiBytes, out uint isOclOff)
    {
        isOclOff = 0;
        for (int off = 0; off + 12 <= swiBytes.Length; off += 4)
        {
            uint w0 = BinaryPrimitives.ReadUInt32LittleEndian(swiBytes.Slice(off, 4));
            if (!TryDecodeArmLdrbImmPos(w0, out int rd, out int rn, out uint imm)) continue;
            if (rn != 0 || imm == 0 || imm > 0x40) continue;
            uint w1 = BinaryPrimitives.ReadUInt32LittleEndian(swiBytes.Slice(off + 4, 4));
            if (w1 != (0xE3500000u | ((uint)rd << 16))) continue; // cmp rd, #0
            uint w2 = BinaryPrimitives.ReadUInt32LittleEndian(swiBytes.Slice(off + 8, 4));
            if ((w2 & 0xFF000000u) == 0x1A000000u) // bne
            {
                isOclOff = imm;
                return true;
            }
        }
        return false;
    }

    private static bool TryFindEarcPortOffset(ReadOnlySpan<byte> ssBytes, out uint earcPortTotalOff)
    {
        earcPortTotalOff = 0;
        uint baseAdd = 0;
        int baseReg = -1;
        for (int off = 0; off + 16 <= ssBytes.Length; off += 4)
        {
            uint w = BinaryPrimitives.ReadUInt32LittleEndian(ssBytes.Slice(off, 4));
            if (TryDecodeArmAddImm(w, out int aRd, out int aRn, out uint aImm) &&
                aRn == 0 && aImm >= 0x10000u && aImm <= 0x40000u)
            {
                baseReg = aRd;
                baseAdd = aImm;
                continue;
            }
            if (baseReg >= 0 && TryDecodeArmLdrImmPos(w, out int lRd, out int lRn, out uint lImm) &&
                lRn == baseReg && lImm >= 0x100u && lImm < 0x1000u)
            {
                // Verify this loaded value is used in an MLA (port_info[earc_port_on_board]) within the next 4 instructions
                for (int k = 1; k <= 4 && off + k * 4 + 4 <= ssBytes.Length; k++)
                {
                    uint wk = BinaryPrimitives.ReadUInt32LittleEndian(ssBytes.Slice(off + k * 4, 4));
                    // ARM MLA: 0xE0200090 mask 0xFFE000F0
                    if ((wk & 0xFFE000F0u) == 0xE0200090u)
                    {
                        int rm = (int)(wk & 0xFu);
                        int rs = (int)((wk >> 8) & 0xFu);
                        if (rm == lRd || rs == lRd)
                        {
                            earcPortTotalOff = baseAdd + lImm;
                            return true;
                        }
                    }
                }
            }
        }
        return false;
    }

    private sealed class AnchorRegTrack
    {
        public int Stage; // 1=Movw, 2=Movt, 3=DerefChain
        public uint MovwOff, MovtOff, MovwMask, MovtMask;
        public string AnchorSym = "";
        public uint AnchorFieldOff;
        public readonly List<uint> Hops = new();

        public AnchorRegTrack Clone()
        {
            var c = new AnchorRegTrack
            {
                Stage = Stage,
                MovwOff = MovwOff,
                MovtOff = MovtOff,
                MovwMask = MovwMask,
                MovtMask = MovtMask,
                AnchorSym = AnchorSym,
                AnchorFieldOff = AnchorFieldOff
            };
            c.Hops.AddRange(Hops);
            return c;
        }
    }

    private static bool TryAnalyzeAnchorLoopback(
        ReadOnlySpan<byte> text,
        uint funcOff,
        uint funcLen,
        Dictionary<uint, KoRelocation> relMap,
        out uint movwRelOff,
        out uint movtRelOff,
        out uint movwMask,
        out uint movtMask,
        out uint anchorFieldOff,
        out uint[] hops)
    {
        movwRelOff = movtRelOff = movwMask = movtMask = anchorFieldOff = 0;
        hops = Array.Empty<uint>();

        var regs = new AnchorRegTrack?[13];
        var isArg1 = new bool[13];
        isArg1[1] = true;

        for (uint rel = 0; rel + 4 <= funcLen; rel += 4)
        {
            uint abs = funcOff + rel;
            uint insn = ReadU32(text, rel);
            uint cond = (insn >> 28) & 0xFu;
            relMap.TryGetValue(abs, out var r);

            if (r != null && r.RelType == KoElfConst.R_ARM_MOVW_ABS_NC && cond == 0xEu && (insn & 0x0FF00000u) == 0x03000000u)
            {
                int rd = (int)((insn >> 12) & 0xFu);
                if (rd < 13)
                {
                    regs[rd] = new AnchorRegTrack
                    {
                        Stage = 1,
                        MovwOff = rel,
                        MovwMask = insn & 0xFFF0F000u,
                        AnchorSym = r.SymName
                    };
                    isArg1[rd] = false;
                }
                continue;
            }
            if (r != null && r.RelType == KoElfConst.R_ARM_MOVT_ABS && cond == 0xEu && (insn & 0x0FF00000u) == 0x03400000u)
            {
                int rd = (int)((insn >> 12) & 0xFu);
                if (rd < 13 && regs[rd] != null && regs[rd]!.Stage == 1 &&
                    string.Equals(regs[rd]!.AnchorSym, r.SymName, StringComparison.Ordinal))
                {
                    regs[rd]!.Stage = 2;
                    regs[rd]!.MovtOff = rel;
                    regs[rd]!.MovtMask = insn & 0xFFF0F000u;
                }
                continue;
            }
            if (r != null) continue;

            if (TryDecodeArmStrbImmPos(insn, out int stRt, out int stRn, out _) &&
                (cond == 0x1u || cond == 0xEu) &&
                stRn < 13 && stRt < 13 && regs[stRn] != null && regs[stRn]!.Stage == 3 && isArg1[stRt])
            {
                var t = regs[stRn]!;
                movwRelOff = t.MovwOff;
                movtRelOff = t.MovtOff;
                movwMask = t.MovwMask;
                movtMask = t.MovtMask;
                anchorFieldOff = t.AnchorFieldOff;
                hops = t.Hops.ToArray();
                return true;
            }

            if (cond != 0xEu) continue;

            if (TryDecodeArmMovReg(insn, out int mRd, out int mRm) && mRd < 13)
            {
                regs[mRd] = mRm < 13 ? regs[mRm]?.Clone() : null;
                isArg1[mRd] = mRm < 13 && isArg1[mRm];
            }
            else if (TryDecodeArmLdrImmPos(insn, out int lRd, out int lRn, out uint lImm) && lRd < 13)
            {
                var src = lRn < 13 ? regs[lRn] : null;
                if (src != null && src.Stage == 2 && lImm < 0x1000u)
                {
                    var nxt = src.Clone();
                    nxt.Stage = 3;
                    nxt.AnchorFieldOff = lImm;
                    regs[lRd] = nxt;
                }
                else if (src != null && src.Stage == 3 && src.Hops.Count < 2 && lImm < 0x1000u)
                {
                    var nxt = src.Clone();
                    nxt.Hops.Add(lImm);
                    regs[lRd] = nxt;
                }
                else
                {
                    regs[lRd] = null;
                }
                isArg1[lRd] = false;
            }
            else if (TryDecodeArmAddImm(insn, out int aRd, out int aRn, out _) && aRd < 13)
            {
                var src = aRn < 13 ? regs[aRn] : null;
                regs[aRd] = src != null && src.Stage == 3 ? src.Clone() : null;
                isArg1[aRd] = false;
            }
        }

        return false;
    }

    // --- ARMv7 instruction decoders ---

    private static uint ReadU32(ReadOnlySpan<byte> span, uint off) =>
        BinaryPrimitives.ReadUInt32LittleEndian(span.Slice((int)off, 4));

    private static uint Ror32(uint v, int rot) => rot == 0 ? v : ((v >> rot) | (v << (32 - rot)));

    private static bool TryDecodeArmMovReg(uint insn, out int rd, out int rm)
    {
        if ((insn & 0xFFFF0FF0u) == 0xE1A00000u)
        {
            rd = (int)((insn >> 12) & 0xFu);
            rm = (int)(insn & 0xFu);
            return true;
        }
        rd = rm = -1;
        return false;
    }

    private static bool TryDecodeArmMovImm(uint insn, out int rd, out uint imm)
    {
        if ((insn & 0xFFEF0000u) == 0xE3A00000u)
        {
            rd = (int)((insn >> 12) & 0xFu);
            int rot = (int)(((insn >> 8) & 0xFu) * 2u);
            imm = Ror32(insn & 0xFFu, rot);
            return true;
        }
        rd = -1; imm = 0;
        return false;
    }

    private static bool TryDecodeArmMovw(uint insn, out int rd, out uint imm16)
    {
        if ((insn & 0xFFF00000u) == 0xE3000000u)
        {
            rd = (int)((insn >> 12) & 0xFu);
            imm16 = ((insn >> 4) & 0xF000u) | (insn & 0xFFFu);
            return true;
        }
        rd = -1; imm16 = 0;
        return false;
    }

    private static bool TryDecodeArmMovt(uint insn, out int rd, out uint imm16)
    {
        if ((insn & 0xFFF00000u) == 0xE3400000u)
        {
            rd = (int)((insn >> 12) & 0xFu);
            imm16 = ((insn >> 4) & 0xF000u) | (insn & 0xFFFu);
            return true;
        }
        rd = -1; imm16 = 0;
        return false;
    }

    private static bool TryDecodeArmLdrImmPos(uint insn, out int rd, out int rn, out uint imm12)
    {
        if ((insn & 0xFFF00000u) == 0xE5900000u)
        {
            rn = (int)((insn >> 16) & 0xFu);
            rd = (int)((insn >> 12) & 0xFu);
            imm12 = insn & 0xFFFu;
            return true;
        }
        rd = rn = -1; imm12 = 0;
        return false;
    }

    private static bool TryDecodeArmLdrImmNeg(uint insn, out int rd, out int rn, out uint imm12)
    {
        if ((insn & 0xFFF00000u) == 0xE5100000u)
        {
            rn = (int)((insn >> 16) & 0xFu);
            rd = (int)((insn >> 12) & 0xFu);
            imm12 = insn & 0xFFFu;
            return true;
        }
        rd = rn = -1; imm12 = 0;
        return false;
    }

    private static bool TryDecodeArmLdrbImmPos(uint insn, out int rd, out int rn, out uint imm12)
    {
        if ((insn & 0xFFF00000u) == 0xE5D00000u)
        {
            rn = (int)((insn >> 16) & 0xFu);
            rd = (int)((insn >> 12) & 0xFu);
            imm12 = insn & 0xFFFu;
            return true;
        }
        rd = rn = -1; imm12 = 0;
        return false;
    }

    private static bool TryDecodeArmStrbImmPos(uint insn, out int rt, out int rn, out uint imm12)
    {
        if ((insn & 0x0FF00000u) == 0x05C00000u)
        {
            rn = (int)((insn >> 16) & 0xFu);
            rt = (int)((insn >> 12) & 0xFu);
            imm12 = insn & 0xFFFu;
            return true;
        }
        rt = rn = -1; imm12 = 0;
        return false;
    }

    private static bool TryDecodeArmAddImm(uint insn, out int rd, out int rn, out uint imm)
    {
        if ((insn & 0xFFF00000u) == 0xE2800000u)
        {
            rn = (int)((insn >> 16) & 0xFu);
            rd = (int)((insn >> 12) & 0xFu);
            int rot = (int)(((insn >> 8) & 0xFu) * 2u);
            imm = Ror32(insn & 0xFFu, rot);
            return true;
        }
        rd = rn = -1; imm = 0;
        return false;
    }

    private static bool TryDecodeArmOrrImm(uint insn, out int rd, out int rn, out uint imm)
    {
        if ((insn & 0xFFF00000u) == 0xE3800000u)
        {
            rn = (int)((insn >> 16) & 0xFu);
            rd = (int)((insn >> 12) & 0xFu);
            int rot = (int)(((insn >> 8) & 0xFu) * 2u);
            imm = Ror32(insn & 0xFFu, rot);
            return true;
        }
        rd = rn = -1; imm = 0;
        return false;
    }

    private static bool TryDecodeArmLslImm(uint insn, out int rd, out int rm, out int shift)
    {
        if ((insn & 0xFFF00070u) == 0xE1A00000u)
        {
            shift = (int)((insn >> 7) & 0x1Fu);
            if (shift > 0)
            {
                rd = (int)((insn >> 12) & 0xFu);
                rm = (int)(insn & 0xFu);
                return true;
            }
        }
        rd = rm = -1; shift = 0;
        return false;
    }

    private static bool TryDecodeArmBranch(uint insn, uint pcOff, out uint cond, out uint targetOff)
    {
        cond = (insn >> 28) & 0xFu;
        if ((insn & 0x0F000000u) == 0x0A000000u && cond != 0xFu)
        {
            int imm24 = (int)(insn & 0x00FFFFFFu);
            if ((imm24 & 0x00800000) != 0) imm24 |= unchecked((int)0xFF000000);
            long t = (long)pcOff + 8L + (long)imm24 * 4L;
            if (t >= 0 && t <= uint.MaxValue)
            {
                targetOff = (uint)t;
                return true;
            }
        }
        targetOff = 0;
        return false;
    }

    private static bool InWindow(uint off, uint start, uint len) => len > 0 && off >= start && off < start + len;

    private static string MapOpenError(string prefix, string err)
    {
        if (err == "unsupported-arch-aarch64" ||
            err.StartsWith("not-et-rel(", StringComparison.Ordinal) ||
            err.StartsWith("unsupported-arch(", StringComparison.Ordinal))
            return err;
        return prefix + err;
    }

    private static string? GetModInfoValue(List<KeyValuePair<string, string>> modInfo, string key)
    {
        for (int i = 0; i < modInfo.Count; i++)
        {
            if (string.Equals(modInfo[i].Key, key, StringComparison.Ordinal))
                return modInfo[i].Value;
        }
        return null;
    }

    private static int FindAsciiString(ReadOnlySpan<byte> haystack, string needle)
    {
        if (string.IsNullOrEmpty(needle)) return -1;
        byte[] pat = Encoding.ASCII.GetBytes(needle + "\0");
        for (int i = 0; i <= haystack.Length - pat.Length; i++)
        {
            if (haystack.Slice(i, pat.Length).SequenceEqual(pat))
                return i;
        }
        return -1;
    }

    private static string BuildFirmwareKey(string vermagic, string sdpSha)
    {
        string verShort = vermagic.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "unknown";
        if (sdpSha.Length >= 12)
            return $"{verShort}:{sdpSha.Substring(0, 12)}";
        return $"{verShort}:live";
    }

    private static SdpHdmiDiscoveryPlan Fail(string reason) =>
        new SdpHdmiDiscoveryPlan { Ok = false, FailClosedReason = reason };
}
