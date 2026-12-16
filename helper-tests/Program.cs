using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LldvBridge;

namespace LldvBridge.Tests;

internal sealed class FakeLldvSysOps : ILldvSysOps
{
    public string? VideoDev { get; set; } = "/dev/video28";
    public bool HasPmPaths { get; set; } = true;
    public int? PmState { get; set; } = 1;
    public int? SourceType { get; set; } = 13; // HDMI 1
    public bool Mounted { get; set; }
    public bool LockShouldTimeout { get; set; }
    public bool FailPmGet { get; set; }
    public bool FailDataReload { get; set; }
    public bool FailBindMount { get; set; }
    public int HpdReturnErrno { get; set; } = 22; // Samsung driver always returns -EINVAL on success
    public string StockRootDir { get; set; }
    public string StageRootDir { get; set; }
    public PersistedEdidState? Persisted { get; set; }
    public bool Stage2Loaded { get; set; }

    public int PmGetCount { get; private set; }
    public int PmPutCount { get; private set; }
    public int DataReloadCount { get; private set; }
    public int MountCount { get; private set; }
    public int UnmountCount { get; private set; }
    public int LockAcquireCount { get; private set; }
    public int LockReleaseCount { get; private set; }
    public List<int> HpdPulsedPorts { get; } = new();
    public List<int> HpdBlockedEarcPorts { get; } = new();

    public FakeLldvSysOps(string stockRootDir, string stageRootDir)
    {
        StockRootDir = stockRootDir;
        StageRootDir = stageRootDir;
    }

    public string? FindHdmiSwitchVideoDevice() => VideoDev;

    public bool TryGetSdpHdmiPmPaths(out string getPath, out string putPath)
    {
        if (HasPmPaths)
        {
            getPath = "/sys/devices/platform/sdp-power/devices/sdp-hdmi/get";
            putPath = "/sys/devices/platform/sdp-power/devices/sdp-hdmi/put";
            return true;
        }
        getPath = "";
        putPath = "";
        return false;
    }

    public int? GetPmState() => PmState;
    public int? GetSourceType() => SourceType;
    public bool IsFirmwareBindMounted() => Mounted;

    public bool EnsureStockSnapshot(out string stockDir, out string error)
    {
        stockDir = StockRootDir;
        error = "";
        return Directory.Exists(StockRootDir);
    }

    public StagedEdidTreeResult BuildStagedEdidTree(string stockDir, IReadOnlyCollection<int> targetPorts, byte[] vsvdb12, bool promote20ExtFlag) =>
        EdidBlock2Builder.BuildStagedTree(stockDir, StageRootDir, targetPorts, vsvdb12, promote20ExtFlag);

    public bool BindMountStagedTree(string stagedDir, out string error)
    {
        if (FailBindMount) { error = "injected-mount-fail"; return false; }
        Mounted = true;
        MountCount++;
        error = "";
        return true;
    }

    public bool UnmountFirmwareDir(out string error)
    {
        if (Mounted) UnmountCount++;
        Mounted = false;
        error = "";
        return true;
    }

    public bool WriteSysfsOne(string path)
    {
        if (path.EndsWith("/get", StringComparison.Ordinal))
        {
            if (FailPmGet) return false;
            PmGetCount++;
            return true;
        }
        if (path.EndsWith("/put", StringComparison.Ordinal))
        {
            PmPutCount++;
            return true;
        }
        return false;
    }

    public bool IoctlEdidDataReload(string videoDevPath, out int errno)
    {
        if (FailDataReload) { errno = 5; return false; }
        DataReloadCount++;
        errno = 0;
        return true;
    }

    public HpdPulseResult IoctlHpdToggle(string videoDevPath, int port, int earcPort, int delayMs)
    {
        if (port == earcPort || port == 3)
        {
            HpdBlockedEarcPorts.Add(port);
            return new HpdPulseResult(HpdPulseStatus.BlockedEarc, port, 0, "hpd-blocked-earc");
        }
        HpdPulsedPorts.Add(port);
        return new HpdPulseResult(HpdPulseStatus.Ok, port, HpdReturnErrno, "ok");
    }

    public EdidVerifyPortReport VerifyPortEdid(string videoDevPath, int port) =>
        new(port, true, "2.1FS", 3, 0x75, true, "");

    public bool TryAcquireCrossShardLock(int timeoutMs, out IDisposable? handle, out string error)
    {
        if (LockShouldTimeout)
        {
            handle = null;
            error = "edid-lock-timeout";
            return false;
        }
        LockAcquireCount++;
        error = "";
        handle = new ActionDispose(() => LockReleaseCount++);
        return true;
    }

    public void SleepMs(int ms) { }
    public PersistedEdidState? ReadPersistedState() => Persisted;
    public void WritePersistedState(PersistedEdidState state) => Persisted = state;
    public void DeletePersistedStateAndStaging() => Persisted = null;
    public bool IsKernelModuleLoaded(string modName) => Stage2Loaded;
    public bool TryUnloadKernelModule(string modName, out int errno) { Stage2Loaded = false; errno = 0; return true; }

    private sealed class ActionDispose : IDisposable
    {
        private readonly Action _a;
        private bool _done;
        public ActionDispose(Action a) => _a = a;
        public void Dispose() { if (_done) return; _done = true; _a(); }
    }
}

internal static class Program
{
    private static int _passed;
    private static int _failed;

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new Exception("ASSERT FAILED: " + msg);
    }

    private static void Test(string name, Action body)
    {
        try
        {
            body();
            _passed++;
            Console.WriteLine($"[PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"[FAIL] {name}: {ex.Message}");
        }
    }

    private static byte[] MakeSyntheticStockEdid512(bool is21Fs)
    {
        byte[] edid = new byte[512];
        // Block 0 header
        edid[0] = 0x00; edid[1] = 0xFF; edid[2] = 0xFF; edid[3] = 0xFF;
        edid[4] = 0xFF; edid[5] = 0xFF; edid[6] = 0xFF; edid[7] = 0x00;
        edid[0x7E] = is21Fs ? (byte)0x03 : (byte)0x01;
        EdidBlock2Builder.FixBlockChecksum(edid.AsSpan(0, 128));

        // Block 1 CTA-861 with realistic ADB (LPCM 2ch + AC3 + EAC3)
        Span<byte> b1 = edid.AsSpan(128, 128);
        b1[0] = 0x02; b1[1] = 0x03; b1[2] = 0x0E; b1[3] = 0xF1;
        b1[4] = 0x29; // Audio Data Block len=9 (3 SADs)
        b1[5] = 0x09; b1[6] = 0x07; b1[7] = 0x07; // LPCM 2ch
        b1[8] = 0x15; b1[9] = 0x07; b1[10] = 0x50; // AC-3
        b1[11] = 0x57; b1[12] = 0x06; b1[13] = 0x01; // E-AC-3 Atmos
        EdidBlock2Builder.FixBlockChecksum(b1);

        // Block 2 CTA-861 matching Samsung 2.1FS (6x 18B DTDs + 15 free pad bytes) or 2.0 (0 DTDs + 123 free bytes)
        Span<byte> b2 = edid.AsSpan(256, 128);
        b2[0] = 0x02; b2[1] = 0x03; b2[2] = 0x04; b2[3] = 0xF0;
        if (is21Fs)
        {
            for (int d = 0; d < 6; d++)
            {
                int off = 4 + d * 18;
                b2[off] = (byte)(0x10 + d);
                b2[off + 1] = (byte)(0x20 + d);
                b2[off + 17] = (byte)(0x80 + d);
            }
        }
        EdidBlock2Builder.FixBlockChecksum(b2);

        // Block 3 CTA-861 empty
        Span<byte> b3 = edid.AsSpan(384, 128);
        b3[0] = 0x02; b3[1] = 0x03; b3[2] = 0x04; b3[3] = 0x00;
        EdidBlock2Builder.FixBlockChecksum(b3);
        return edid;
    }

    // Minimal mirror of vetro-audio-bridge Block 1 Audio SAD injector for commutativity verification
    private static void SimulateAudioBridgeBlock1Patch(byte[] edid512)
    {
        Span<byte> b1 = edid512.AsSpan(128, 128);
        byte dtdOff = b1[2];
        // Find ADB (tag == 1) and append 3-byte DTS SAD (3D 07 C0) shifting tail by +3
        int pos = 4;
        while (pos < dtdOff)
        {
            int tag = (b1[pos] >> 5) & 7;
            int blen = b1[pos] & 0x1F;
            if (tag == 1)
            {
                int insertAt = pos + 1 + blen;
                for (int i = 126; i >= insertAt + 3; i--) b1[i] = b1[i - 3];
                b1[insertAt] = 0x3D; b1[insertAt + 1] = 0x07; b1[insertAt + 2] = 0xC0;
                b1[pos] = (byte)((1 << 5) | (blen + 3));
                b1[2] = (byte)(dtdOff + 3);
                EdidBlock2Builder.FixBlockChecksum(b1);
                return;
            }
            pos += 1 + blen;
        }
        throw new Exception("ADB not found in Block 1");
    }

    private static string CreateTempStockTree()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lldv-test-stock-" + Guid.NewGuid().ToString("N"));
        string d21 = Path.Combine(dir, "4K_1", "2.1FS");
        string d20 = Path.Combine(dir, "4K_1", "2.0");
        Directory.CreateDirectory(d21);
        Directory.CreateDirectory(d20);
        string h21 = Compat.ToHexUpper(MakeSyntheticStockEdid512(is21Fs: true));
        string h20 = Compat.ToHexUpper(MakeSyntheticStockEdid512(is21Fs: false));
        for (int p = 1; p <= 4; p++)
        {
            File.WriteAllText(Path.Combine(d21, $"hdmi{p}"), h21, Encoding.ASCII);
            File.WriteAllText(Path.Combine(d20, $"hdmi{p}"), h20, Encoding.ASCII);
        }
        return dir;
    }

    public static int Main()
    {
        Test("VsvdbCodec encodes & decodes S90C 1000/1100/1300/1500 nit presets bit-exactly", () =>
        {
            var p1000 = DisplayProfile.FromPreset("s90c-1000");
            byte[] v1000 = VsvdbCodec.EncodeV2(p1000);
            Assert(v1000.Length == 12, "len 12");
            Assert(v1000[0] == 0xEB && v1000[1] == 0x01 && v1000[2] == 0x46 && v1000[3] == 0xD0 && v1000[4] == 0x00, "header+OUI");
            var dec = VsvdbCodec.DecodeV2(v1000);
            Assert(dec.Version == 2, "version 2");
            Assert(dec.DmVersionMajor == 4, "DM 4.x");
            Assert(dec.Yuv422_12Bit, "YUV422 12-bit enabled");
            Assert(dec.InterfaceMode == DvInterfaceMode.LowLatencyOnly, "LLDV-only interface (0)");
            Assert(dec.TargetMaxNits >= 950 && dec.TargetMaxNits <= 1150, $"1000 nit quantizes cleanly ({dec.TargetMaxNits:F1})");
            Assert(dec.TargetMinNits >= 0.004 && dec.TargetMinNits <= 0.007, $"0.005 nit quantizes cleanly ({dec.TargetMinNits:F5})");
            Assert(Math.Abs(dec.Rx - 0.680) < 0.005 && Math.Abs(dec.Gy - 0.690) < 0.005, "DCI-P3 primaries");

            var p1300 = VsvdbCodec.DecodeV2(VsvdbCodec.EncodeV2(DisplayProfile.FromPreset("s90c-1300")));
            var p1500 = VsvdbCodec.DecodeV2(VsvdbCodec.EncodeV2(DisplayProfile.FromPreset("s90c-1500")));
            Assert(p1300.TargetMaxNits > dec.TargetMaxNits, "1300 > 1000");
            Assert(p1500.TargetMaxNits > p1300.TargetMaxNits, "1500 > 1300");

            var bt = VsvdbCodec.DecodeV2(VsvdbCodec.EncodeV2(DisplayProfile.FromPreset("s90c-1000", colorSpace: "bt2020")));
            Assert(Math.Abs(bt.Rx - 0.708) < 0.005 && Math.Abs(bt.Gx - 0.170) < 0.005 && Math.Abs(bt.Gy - 0.797) < 0.005, "BT.2020 primaries");
        });

        Test("VsvdbCodec builds synchronized 27-byte CTA-861.3 HDR10 DRM InfoFrame (Stage 2)", () =>
        {
            var prof = DisplayProfile.FromPreset("s90c-1000");
            byte[] drm = VsvdbCodec.BuildHdr10DrmInfoFrame27(prof);
            Assert(drm.Length == 27, "27 bytes");
            Assert(drm[0] == 0x02, "EOTF = ST.2084 PQ");
            Assert(drm[1] == 0x00, "Static Metadata Type 1");
            Assert(BinaryPrimitives.ReadUInt16LittleEndian(drm.AsSpan(14, 2)) == 15635, "D65 Wx");
            Assert(BinaryPrimitives.ReadUInt16LittleEndian(drm.AsSpan(16, 2)) == 16450, "D65 Wy");
            Assert(BinaryPrimitives.ReadUInt16LittleEndian(drm.AsSpan(18, 2)) == 1000, "MaxMDL 1000");
            Assert(BinaryPrimitives.ReadUInt16LittleEndian(drm.AsSpan(20, 2)) == 50, "MinMDL 0.005 nit (50 * 0.0001)");
            Assert(BinaryPrimitives.ReadUInt16LittleEndian(drm.AsSpan(22, 2)) == 1000, "MaxCLL 1000");
            Assert(BinaryPrimitives.ReadUInt16LittleEndian(drm.AsSpan(24, 2)) == 400, "MaxFALL 400");
        });

        Test("EdidBlock2Builder patches synthetic 2.1FS & 2.0 while preserving Block 1 and DTDs", () =>
        {
            byte[] vsvdb = VsvdbCodec.EncodeV2(DisplayProfile.FromPreset("s90c-1000"));

            // 2.1FS: 6 DTDs preserved at 16..123, Block 1 byte-exact unchanged
            byte[] edid21 = MakeSyntheticStockEdid512(is21Fs: true);
            byte[] b1Orig = edid21.AsSpan(128, 128).ToArray();
            byte[] dtdsOrig = edid21.AsSpan(256 + 4, 6 * 18).ToArray();

            var res21 = EdidBlock2Builder.PatchBlock2InPlace(edid21, vsvdb, promoteExtFlagTo3: false);
            Assert(res21.Ok && res21.All4ChecksumsValid, $"2.1FS patch ok ({res21.Reason})");
            Assert(res21.OrigB2DtdOff == 4 && res21.NewB2DtdOff == 16, "b2[2] 4 -> 16");
            Assert(res21.PreservedDtdCount == 6 && res21.FreePadAfter == 3, "6 DTDs + 3 free pad bytes");
            Assert(edid21.AsSpan(128, 128).SequenceEqual(b1Orig), "Block 1 untouched");
            Assert(edid21.AsSpan(256 + 4, 12).SequenceEqual(vsvdb), "VSVDB written at b2[4..15]");
            Assert(edid21.AsSpan(256 + 16, 6 * 18).SequenceEqual(dtdsOrig), "all 6 DTDs preserved intact");

            // 2.0 with promoteExtFlag=false keeps b0[0x7E] == 0x01; with true sets 0x03
            byte[] edid20Off = MakeSyntheticStockEdid512(is21Fs: false);
            var rOff = EdidBlock2Builder.PatchBlock2InPlace(edid20Off, vsvdb, promoteExtFlagTo3: false);
            Assert(rOff.Ok && edid20Off[0x7E] == 0x01 && rOff.All4ChecksumsValid, "2.0 promote=false keeps 0x7E=1");

            byte[] edid20On = MakeSyntheticStockEdid512(is21Fs: false);
            var rOn = EdidBlock2Builder.PatchBlock2InPlace(edid20On, vsvdb, promoteExtFlagTo3: true);
            Assert(rOn.Ok && edid20On[0x7E] == 0x03 && rOn.All4ChecksumsValid, "2.0 promote=true sets 0x7E=3");
        });

        Test("Real pulled S90C stock EDID fixtures (2.1FS & 2.0 hdmi1..4) patch cleanly + Block 1/2 commutativity", () =>
        {
            string pulledRoot = @"E:\tmp\hdmi_ref\lib\firmware\hdmiedid\4K_1";
            if (!Directory.Exists(pulledRoot))
            {
                Console.WriteLine("  (skipped: pulled S90C fixtures not present on this host)");
                return;
            }
            byte[] vsvdb = VsvdbCodec.EncodeV2(DisplayProfile.FromPreset("s90c-1000"));
            int checkedCount = 0;

            foreach (string mode in new[] { "2.1FS", "2.0" })
            {
                foreach (int port in new[] { 1, 2, 4 })
                {
                    string file = Path.Combine(pulledRoot, mode, $"hdmi{port}");
                    Assert(File.Exists(file), $"fixture exists: {file}");
                    string stockHex = File.ReadAllText(file, Encoding.ASCII);
                    Assert(EdidBlock2Builder.IsValidSamsungEdidHex(stockHex), $"stock hex valid: {mode}/hdmi{port}");

                    string? patchedHex = EdidBlock2Builder.PatchSamsungHexText(stockHex, vsvdb, promoteExtFlagTo3: false, out var pr);
                    Assert(pr.Ok && patchedHex != null, $"patch ok: {mode}/hdmi{port} ({pr.Reason})");
                    Assert(EdidBlock2Builder.IsValidSamsungEdidHex(patchedHex!), "output is strictly 1024 UPPERCASE [0-9A-F], zero newline");
                    Assert(patchedHex!.Substring(256, 256) == stockHex.Substring(256, 256), $"Block 1 100% untouched on {mode}/hdmi{port}");

                    // Commutativity test with vetro-audio-bridge Block 1 audio SAD patch:
                    // Order A: LLDV Block 2 first -> Audio Block 1 second
                    Assert(Compat.TryFromHexStrictUpper(stockHex, out byte[] orderA), "decode stock A");
                    Assert(EdidBlock2Builder.PatchBlock2InPlace(orderA, vsvdb, false).Ok, "Order A step 1");
                    SimulateAudioBridgeBlock1Patch(orderA);

                    // Order B: Audio Block 1 first -> LLDV Block 2 second
                    Assert(Compat.TryFromHexStrictUpper(stockHex, out byte[] orderB), "decode stock B");
                    SimulateAudioBridgeBlock1Patch(orderB);
                    Assert(EdidBlock2Builder.PatchBlock2InPlace(orderB, vsvdb, false).Ok, "Order B step 2");

                    Assert(orderA.SequenceEqual(orderB), $"Exact byte-for-byte commutativity on {mode}/hdmi{port}!");
                    Assert(EdidBlock2Builder.ValidateAll4BlockChecksums(orderA), $"All 4 checksums valid after combined patch on {mode}/hdmi{port}");
                    checkedCount++;
                }
            }
            Assert(checkedCount == 6, "verified all 6 real S90C source-port fixtures");
        });

        Test("MICOM SPI anti-wear: 100 poll ticks with unchanged config trigger STRICTLY 1 DATA_RELOAD", () =>
        {
            string stock = CreateTempStockTree();
            string stage = Path.Combine(Path.GetTempPath(), "lldv-test-stage-" + Guid.NewGuid().ToString("N"));
            try
            {
                var sys = new FakeLldvSysOps(stock, stage) { PmState = 1, SourceType = 13 };
                var ctrl = new LldvController(sys);
                var cfg = new LldvConfig { Enabled = true, Preset = "s90c-1000", TargetPorts = new[] { 1, 2, 4 }, AutoHpd = true };

                DateTime t0 = new DateTime(2026, 12, 16, 0, 0, 0, DateTimeKind.Utc);
                // First tick starts wake-settle (0 reloads yet)
                var s0 = ctrl.Update(cfg, t0);
                Assert(s0.State == "standby-wait" && s0.Reason == "wake-settle", "wake-settle before first reload");
                Assert(sys.DataReloadCount == 0, "0 reloads during wake-settle");

                // After 11s -> applies ONCE + 1 auto-HPD on HDMI 1
                var s1 = ctrl.Update(cfg, t0.AddSeconds(11));
                Assert(s1.State == "active" && s1.Mounted, "active after wake-settle");
                Assert(sys.DataReloadCount == 1, "strictly 1 DATA_RELOAD on enable");
                Assert(sys.HpdPulsedPorts.SequenceEqual(new[] { 1 }), "auto-HPD fired once on active HDMI 1");

                // 100 consecutive poll ticks with unchanged config -> ZERO additional reloads & ZERO extra HPDs!
                for (int i = 1; i <= 100; i++)
                {
                    var si = ctrl.Update(cfg, t0.AddSeconds(11 + i * 2));
                    Assert(si.State == "active", "remains active");
                }
                Assert(sys.DataReloadCount == 1, $"100 ticks -> still 1 DATA_RELOAD (got {sys.DataReloadCount})");
                Assert(sys.HpdPulsedPorts.Count == 1, "no duplicate HPD on same port");
                Assert(sys.PmGetCount == sys.PmPutCount, "strict sdp-hdmi/get..put parity");
                Assert(sys.LockAcquireCount == sys.LockReleaseCount, "strict lock parity");

                // Change Stage 2 DRM mode only (same Block 2 VSVDB) -> 0 extra DATA_RELOADs!
                cfg.DrmInfoFrameMode = "auto-lldv";
                ctrl.Update(cfg, t0.AddSeconds(250));
                Assert(sys.DataReloadCount == 1, "DRM-only change does not touch MICOM SPI");

                // Change preset to 1300 nit -> triggers exactly 1 new reload (count == 2)
                cfg.Preset = "s90c-1300";
                ctrl.Update(cfg, t0.AddSeconds(260));
                Assert(sys.DataReloadCount == 2, "preset change triggers 1 reload");

                // Disable -> unmount + 1 restore reload (count == 3)
                cfg.Enabled = false;
                var sOff = ctrl.Update(cfg, t0.AddSeconds(270));
                Assert(sOff.State == "disabled" && !sOff.Mounted, "disabled & unmounted");
                Assert(sys.DataReloadCount == 3, "restore triggers 1 reload");
                Assert(sys.PmGetCount == sys.PmPutCount, "sdp-hdmi/get..put parity after restore");
            }
            finally
            {
                try { Directory.Delete(stock, true); } catch { }
                try { if (Directory.Exists(stage)) Directory.Delete(stage, true); } catch { }
            }
        });

        Test("Hard eARC HPD Guard blocks HDMI 3 (port_num=2) in both Controller and LinuxLldvSysOps", () =>
        {
            string stock = CreateTempStockTree();
            string stage = Path.Combine(Path.GetTempPath(), "lldv-test-earc-" + Guid.NewGuid().ToString("N"));
            try
            {
                var sys = new FakeLldvSysOps(stock, stage) { PmState = 1, SourceType = 15 /* HDMI 3 eARC */ };
                var ctrl = new LldvController(sys);

                // Even if caller passes port=3 and earcPort=1, HDMI 3 is STILL hard-blocked!
                var r1 = ctrl.TriggerManualHpd(3, earcPort: 3);
                var r2 = ctrl.TriggerManualHpd(3, earcPort: 1);
                Assert(r1.Status == HpdPulseStatus.BlockedEarc, "HDMI 3 blocked");
                Assert(r2.Status == HpdPulseStatus.BlockedEarc, "HDMI 3 hard-blocked regardless of earcPort");
                Assert(sys.HpdPulsedPorts.Count == 0 && sys.PmGetCount == 0, "zero ioctl & zero PM get on blocked eARC");

                // Direct LinuxLldvSysOps gate also blocks before open()
                var linuxOps = new LinuxLldvSysOps();
                var rLinux = linuxOps.IoctlHpdToggle("/dev/video28", port: 3, earcPort: 3, delayMs: 1500);
                Assert(rLinux.Status == HpdPulseStatus.BlockedEarc, "LinuxLldvSysOps hard-blocks HDMI 3");

                // Config normalization strips port 3 from targetPorts
                var cfg = new LldvConfig { TargetPorts = new[] { 1, 3, 4 } };
                Assert(cfg.NormalizedNonEarcPorts().SequenceEqual(new[] { 1, 4 }), "port 3 stripped from targetPorts");
            }
            finally
            {
                try { Directory.Delete(stock, true); } catch { }
                try { if (Directory.Exists(stage)) Directory.Delete(stage, true); } catch { }
            }
        });

        Test("Standby guard (pmState != 1) prevents PM get / DATA_RELOAD / HPD, and rollback on reload failure is clean", () =>
        {
            string stock = CreateTempStockTree();
            string stage = Path.Combine(Path.GetTempPath(), "lldv-test-pm-" + Guid.NewGuid().ToString("N"));
            try
            {
                var sys = new FakeLldvSysOps(stock, stage) { PmState = 0, SourceType = 13 };
                var ctrl = new LldvController(sys);
                var cfg = new LldvConfig { Enabled = true, TargetPorts = new[] { 1 } };

                DateTime t0 = new DateTime(2026, 12, 16, 0, 0, 0, DateTimeKind.Utc);
                var sStandby = ctrl.Update(cfg, t0);
                Assert(sStandby.State == "standby-wait", "standby-wait when pmState=0");
                Assert(sys.PmGetCount == 0 && sys.DataReloadCount == 0 && !sys.Mounted, "zero HW ops in standby");

                var hpdStandby = ctrl.TriggerManualHpd(1);
                Assert(hpdStandby.Status == HpdPulseStatus.StandbyBlocked, "HPD blocked in standby");

                // Wake up with injected DATA_RELOAD failure -> must unmount cleanly and release sdp-hdmi/put!
                sys.PmState = 1;
                sys.FailDataReload = true;
                ctrl.Update(cfg, t0.AddSeconds(1)); // start wake-settle
                var sFail = ctrl.Update(cfg, t0.AddSeconds(12));
                Assert(sFail.State == "error" && !sys.Mounted, "rolled back mount on DATA_RELOAD failure");
                Assert(sys.PmGetCount == 1 && sys.PmPutCount == 1, "sdp-hdmi/put released in finally on error");
                Assert(sys.LockAcquireCount == sys.LockReleaseCount, "lock released on error");

                // If enabled while awake then disabled in standby -> umounts purely in RAM with 0 DATA_RELOAD!
                sys.FailDataReload = false;
                var sOk = ctrl.Update(cfg, t0.AddSeconds(20));
                Assert(sOk.State == "active" && sys.Mounted && sys.DataReloadCount == 1, "active when awake");
                sys.PmState = 2; // standby
                cfg.Enabled = false;
                var sOffStandby = ctrl.Update(cfg, t0.AddSeconds(25));
                Assert(sOffStandby.State == "disabled" && !sys.Mounted, "unmounted in standby");
                Assert(sys.DataReloadCount == 1, "0 DATA_RELOAD during standby disable");
            }
            finally
            {
                try { Directory.Delete(stock, true); } catch { }
                try { if (Directory.Exists(stage)) Directory.Delete(stage, true); } catch { }
            }
        });

        Test("CrossShardLock enforces mutual exclusion across concurrent threads and times out cleanly", () =>
        {
            string lockFile = Path.Combine(Path.GetTempPath(), "vetro-hdmi-edid-test-" + Guid.NewGuid().ToString("N") + ".lock");
            try
            {
                Assert(CrossShardLock.TryAcquire(lockFile, 1000, out var lk1, out string err1), $"first acquire ok ({err1})");
                using (lk1)
                {
                    // Second acquire while held must time out cleanly
                    bool ok2 = CrossShardLock.TryAcquire(lockFile, 150, out var lk2, out string err2);
                    Assert(!ok2 && lk2 == null && err2 == "edid-lock-timeout", $"expected timeout, got ok={ok2} err={err2}");

                    // Start contender thread that succeeds right after lk1 disposes
                    bool contenderGot = false;
                    var t = Task.Run(() =>
                    {
                        if (CrossShardLock.TryAcquire(lockFile, 2000, out var lk3, out _))
                        {
                            using (lk3) { contenderGot = true; }
                        }
                    });
                    Thread.Sleep(100);
                    lk1!.Dispose();
                    Assert(t.Wait(2000) && contenderGot, "contender acquired lock after release");
                }
            }
            finally
            {
                try { if (File.Exists(lockFile)) File.Delete(lockFile); } catch { }
            }
        });

        Test("ParseDmesgEdidReport extracts 256-byte EDID ignoring dmesg timestamps and detects 2.0 vs 2.1FS", () =>
        {
            byte[] b21 = MakeSyntheticStockEdid512(is21Fs: true);
            b21[128 + 2] = 0x75; // 2.1FS Block 1 DTD offset
            var sb = new StringBuilder();
            sb.AppendLine("[  42.123456] [PONTUSM] EDID Verify --------------> [ OK ]");
            sb.AppendLine("[  42.200000] [PONTUSM] Port [3] ReadEDID is Success!");
            for (int row = 0; row < 16; row++)
            {
                sb.Append($"[  42.{210000 + row:D6}] ");
                for (int col = 0; col < 16; col++)
                {
                    sb.Append(b21[row * 16 + col].ToString("x2"));
                    if (col < 15) sb.Append(' ');
                }
                sb.AppendLine();
            }
            var rep = LinuxLldvSysOps.ParseDmesgEdidReport(sb.ToString(), logicalPort: 1);
            Assert(rep.ReadOk && rep.VerifyOkInDmesg, $"parsed ok ({rep.Error})");
            Assert(rep.DetectedMode == "2.1FS" && rep.Block0ExtFlag == 0x03 && rep.Block1DtdOff == 0x75, "detected 2.1FS");
        });

        Console.WriteLine($"C# TESTS DONE: passed={_passed} failed={_failed}");
        return _failed == 0 ? 0 : 1;
    }
}
