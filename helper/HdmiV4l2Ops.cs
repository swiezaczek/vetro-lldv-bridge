using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace LldvBridge;

public enum HpdPulseStatus
{
    Ok,
    BlockedEarc,
    InvalidPort,
    StandbyBlocked,
    LockTimeout,
    PmGetFailed,
    DeviceMissing,
    IoctlFailed
}

public sealed record HpdPulseResult(HpdPulseStatus Status, int Port, int Errno, string Detail);

public sealed record EdidVerifyPortReport(
    int Port,
    bool ReadOk,
    string DetectedMode,      // "2.1FS" | "2.0" | "unknown"
    byte Block0ExtFlag,
    byte Block1DtdOff,
    bool VerifyOkInDmesg,
    string Error);

public sealed class PersistedEdidState
{
    public bool Mounted { get; set; }
    public string AppliedTreeSha256 { get; set; } = "";
    public string PresetId { get; set; } = "";
    public string VsvdbHex { get; set; } = "";
    public int ReloadCount { get; set; }
    public string LastReloadUtc { get; set; } = "";
    public int[] TargetPorts { get; set; } = Array.Empty<int>();
    public bool Promote20ExtFlag { get; set; }
}

internal interface ILldvSysOps
{
    string? FindHdmiSwitchVideoDevice();
    bool TryGetSdpHdmiPmPaths(out string getPath, out string putPath);
    int? GetPmState();
    int? GetSourceType();
    bool IsFirmwareBindMounted();
    bool EnsureStockSnapshot(out string stockDir, out string error);
    StagedEdidTreeResult BuildStagedEdidTree(string stockDir, IReadOnlyCollection<int> targetPorts, byte[] vsvdb12, bool promote20ExtFlag);
    bool BindMountStagedTree(string stagedDir, out string error);
    bool UnmountFirmwareDir(out string error);
    bool WriteSysfsOne(string path);
    bool IoctlEdidDataReload(string videoDevPath, out int errno);
    HpdPulseResult IoctlHpdToggle(string videoDevPath, int port, int earcPort, int delayMs);
    EdidVerifyPortReport VerifyPortEdid(string videoDevPath, int port);
    bool TryAcquireCrossShardLock(int timeoutMs, out IDisposable? handle, out string error);
    void SleepMs(int ms);
    PersistedEdidState? ReadPersistedState();
    void WritePersistedState(PersistedEdidState state);
    void DeletePersistedStateAndStaging();
    bool IsKernelModuleLoaded(string modName);
    bool TryLoadKernelModule(string modName, byte[] koBytes, out int errno);
    bool TryUnloadKernelModule(string modName, out int errno);
    bool TryResolveKernelModulePaths(out string cmacPath, out string sdpHdmiPath);
    SdpHdmiDiscoveryPlan DiscoverStage2Kernel(string cmacPath, string sdpHdmiPath);
}

internal sealed unsafe class LinuxLldvSysOps : ILldvSysOps
{
    public const string WorkDir = "/tmp/vetro-lldv-bridge";
    public const string StockDirPath = WorkDir + "/stock_hdmiedid";
    public const string StageDirPath = WorkDir + "/hdmiedid";
    public const string StateFilePath = WorkDir + "/edid-state.json";
    public const string StatusFilePath = WorkDir + "/status.json";
    public const string FirmwareEdidDir = "/lib/firmware/hdmiedid";
    public const string CleanStopSentinelPath = "/tmp/vldv.ok";

    // Verified Samsung PontusM V4L2 ioctl numbers on ARMv7 Tizen 9
    private const uint VIDIOC_S_CTRL = 0xC008561Cu;
    private const uint VIDIOC_S_EXT_CTRLS = 0xC0185648u;
    private const uint VIDIOC_G_EDID = 0xC0245628u;

    private const uint V4L2_CTRL_CLASS_DV = 0x00A00000u;
    private const uint V4L2_CID_DV_S_EDID_DATA_RELOAD = 0x00A009CFu;
    private const uint V4L2_CID_DV_S_HPD_TOGGLE_WITH_TIME = 0x00A009C7u;

    private const int O_RDONLY = 0;
    private const int O_RDWR = 2;
    private const int O_NONBLOCK = 0x800;
    private const int O_CLOEXEC = 0x80000;
    private const int ERRNO_EINVAL = 22;
    private const int ERRNO_ENOSYS = 38;
    private const int SYS_delete_module = 129;
    private const int SYS_finit_module = 379;

    [StructLayout(LayoutKind.Sequential)]
    private struct V4l2Control
    {
        public uint Id;
        public int Value;
    }

    // 32-bit ARMv7 struct v4l2_ext_control (20 bytes, packed)
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct V4l2ExtControl32
    {
        public uint Id;
        public uint Size;
        public uint Reserved2;
        public uint PtrValue;
        public uint HighPad;
    }

    // 32-bit ARMv7 struct v4l2_ext_controls (24 bytes)
    [StructLayout(LayoutKind.Sequential)]
    private struct V4l2ExtControls32
    {
        public uint CtrlClass;
        public uint Count;
        public uint ErrorIdx;
        public uint Reserved0;
        public uint Reserved1;
        public uint ControlsPtr;
    }

    // 32-bit ARMv7 struct v4l2_edid (36 bytes)
    [StructLayout(LayoutKind.Sequential)]
    private struct V4l2Edid32
    {
        public uint Pad;
        public uint StartBlock;
        public uint Blocks;
        public uint Reserved0;
        public uint Reserved1;
        public uint Reserved2;
        public uint Reserved3;
        public uint Reserved4;
        public uint EdidPtr;
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int NativeOpen([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int NativeClose(int fd);

    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static extern int NativeIoctlCtrl(int fd, uint request, ref V4l2Control ctrl);

    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static extern int NativeIoctlExtCtrls(int fd, uint request, ref V4l2ExtControls32 ctrls);

    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static extern int NativeIoctlEdid(int fd, uint request, ref V4l2Edid32 edid);

    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern int NativeSyscallDeleteModule(int number, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int flags);

    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern int NativeSyscallFinitModule(int number, int fd, [MarshalAs(UnmanagedType.LPUTF8Str)] string paramValues, int flags);

    public string? FindHdmiSwitchVideoDevice()
    {
        if (!Compat.IsLinux()) return null;
        try
        {
            const string v4lBase = "/sys/class/video4linux";
            if (!Directory.Exists(v4lBase)) return null;
            foreach (string dir in Directory.GetDirectories(v4lBase, "video*"))
            {
                string nameFile = Path.Combine(dir, "name");
                if (!File.Exists(nameFile)) continue;
                string name = File.ReadAllText(nameFile).Trim();
                if (string.Equals(name, "hdmi_switch", StringComparison.Ordinal))
                {
                    string devPath = "/dev/" + Path.GetFileName(dir);
                    if (File.Exists(devPath)) return devPath;
                }
            }
        }
        catch { }
        return null;
    }

    public bool TryGetSdpHdmiPmPaths(out string getPath, out string putPath)
    {
        getPath = "/sys/devices/platform/sdp-power/devices/sdp-hdmi/get";
        putPath = "/sys/devices/platform/sdp-power/devices/sdp-hdmi/put";
        if (Compat.IsLinux() && File.Exists(getPath) && File.Exists(putPath))
            return true;
        getPath = "";
        putPath = "";
        return false;
    }

    public int? GetPmState() => NativeVconf.TryGetPmState();
    public int? GetSourceType() => NativeVconf.TryGetSourceType();

    public bool IsFirmwareBindMounted()
    {
        if (!Compat.IsLinux()) return false;
        try
        {
            string path = File.Exists("/proc/1/mountinfo") ? "/proc/1/mountinfo" : "/proc/self/mountinfo";
            foreach (string line in File.ReadLines(path))
            {
                if (line.Contains("/hdmiedid ", StringComparison.Ordinal))
                    return true;
            }
        }
        catch { }
        return false;
    }

    public bool EnsureStockSnapshot(out string stockDir, out string error)
    {
        stockDir = StockDirPath;
        error = "";
        try
        {
            if (Directory.Exists(StockDirPath) &&
                File.Exists(Path.Combine(StockDirPath, "4K_1", "2.1FS", "hdmi1")))
            {
                return true;
            }
            // Never snapshot from a bind-mounted /lib/firmware/hdmiedid!
            if (IsFirmwareBindMounted())
            {
                if (!UnmountFirmwareDir(out string umErr))
                {
                    error = "pre-snapshot-umount-failed:" + umErr;
                    return false;
                }
            }
            if (!Directory.Exists(FirmwareEdidDir))
            {
                error = "firmware-hdmiedid-missing";
                return false;
            }
            string tmp = StockDirPath + ".tmp-" + Compat.ProcessId;
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
            CopyTree(FirmwareEdidDir, tmp);
            if (Directory.Exists(StockDirPath)) Directory.Delete(StockDirPath, true);
            Directory.Move(tmp, StockDirPath);
            return true;
        }
        catch (Exception ex)
        {
            error = "snapshot-failed:" + ex.Message;
            return false;
        }
    }

    public StagedEdidTreeResult BuildStagedEdidTree(string stockDir, IReadOnlyCollection<int> targetPorts, byte[] vsvdb12, bool promote20ExtFlag)
    {
        var res = EdidBlock2Builder.BuildStagedTree(stockDir, StageDirPath, targetPorts, vsvdb12, promote20ExtFlag);
        if (res.Ok && Compat.IsLinux())
        {
            RunProcess("/usr/bin/chsmack", new[] { "-a", "_", "-r", StageDirPath }, 3000);
        }
        return res;
    }

    public bool BindMountStagedTree(string stagedDir, out string error)
    {
        error = "";
        if (!Compat.IsLinux()) { error = "non-linux"; return false; }
        if (IsFirmwareBindMounted())
        {
            UnmountFirmwareDir(out _);
        }
        var res = RunProcess("/usr/bin/nsenter", new[] { "-t", "1", "-m", "--", "mount", "--bind", stagedDir, FirmwareEdidDir }, 5000);
        if (!res.Ok)
        {
            error = string.IsNullOrEmpty(res.Stderr) ? $"mount-rc({res.ExitCode})" : res.Stderr.Trim();
            return false;
        }
        return IsFirmwareBindMounted();
    }

    public bool UnmountFirmwareDir(out string error)
    {
        error = "";
        if (!Compat.IsLinux()) return true;
        if (!IsFirmwareBindMounted()) return true;
        var res = RunProcess("/usr/bin/nsenter", new[] { "-t", "1", "-m", "--", "umount", FirmwareEdidDir }, 5000);
        if (!res.Ok && IsFirmwareBindMounted())
        {
            error = string.IsNullOrEmpty(res.Stderr) ? $"umount-rc({res.ExitCode})" : res.Stderr.Trim();
            return false;
        }
        return !IsFirmwareBindMounted();
    }

    public bool WriteSysfsOne(string path)
    {
        if (!Compat.IsLinux() || string.IsNullOrEmpty(path)) return false;
        try
        {
            File.WriteAllText(path, "1\n", Encoding.ASCII);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool IoctlEdidDataReload(string videoDevPath, out int errno)
    {
        errno = 0;
        if (!Compat.IsLinux() || string.IsNullOrEmpty(videoDevPath)) { errno = 38; return false; }
        int fd = NativeOpen(videoDevPath, O_RDWR | O_NONBLOCK | O_CLOEXEC);
        if (fd < 0)
        {
            errno = Marshal.GetLastWin32Error();
            return false;
        }
        try
        {
            var ctrl = new V4l2Control { Id = V4L2_CID_DV_S_EDID_DATA_RELOAD, Value = 1 };
            int rc = NativeIoctlCtrl(fd, VIDIOC_S_CTRL, ref ctrl);
            if (rc != 0)
            {
                errno = Marshal.GetLastWin32Error();
                return false;
            }
            return true;
        }
        finally
        {
            NativeClose(fd);
        }
    }

    /// <summary>
    /// Zero-kmod HPD pulse via VIDIOC_S_EXT_CTRLS (0x00A009C7).
    /// HARD SAFETY GUARD: NEVER opens /dev/video28 or pulses HPD for the eARC port (HDMI 3, port_num=2)!
    /// </summary>
    public HpdPulseResult IoctlHpdToggle(string videoDevPath, int port, int earcPort, int delayMs)
    {
        if (port < 1 || port > 4)
            return new HpdPulseResult(HpdPulseStatus.InvalidPort, port, 0, "port-out-of-range");

        // HARD eARC GUARD (Layer 2 defense-in-depth): NEVER touch HDMI 3 / eARC port!
        if (port == earcPort || port == 3)
            return new HpdPulseResult(HpdPulseStatus.BlockedEarc, port, 0, "hpd-blocked-earc");

        if (!Compat.IsLinux() || string.IsNullOrEmpty(videoDevPath))
            return new HpdPulseResult(HpdPulseStatus.DeviceMissing, port, 38, "device-missing");

        int fd = NativeOpen(videoDevPath, O_RDWR | O_NONBLOCK | O_CLOEXEC);
        if (fd < 0)
            return new HpdPulseResult(HpdPulseStatus.IoctlFailed, port, Marshal.GetLastWin32Error(), "open-failed");

        try
        {
            uint portNum = (uint)(port - 1); // HDMI 1..4 -> 0..3 (never 2!)
            uint clampedDelay = (uint)Math.Clamp(delayMs, 500, 3000);
            uint* payload = stackalloc uint[2];
            payload[0] = portNum;
            payload[1] = clampedDelay;

            var extCtrl = new V4l2ExtControl32
            {
                Id = V4L2_CID_DV_S_HPD_TOGGLE_WITH_TIME,
                Size = 8,
                Reserved2 = 0,
                PtrValue = (uint)(nuint)payload,
                HighPad = 0
            };
            var ctrls = new V4l2ExtControls32
            {
                CtrlClass = V4L2_CTRL_CLASS_DV,
                Count = 1,
                ErrorIdx = 0,
                ControlsPtr = (uint)(nuint)(&extCtrl)
            };

            int rc = NativeIoctlExtCtrls(fd, VIDIOC_S_EXT_CTRLS, ref ctrls);
            int err = rc == 0 ? 0 : Marshal.GetLastWin32Error();
            // Samsung tztv_hdmi_switch_set_hpd_toggle_with_time always returns -EINVAL (22) even on success!
            if (rc == 0 || err == ERRNO_EINVAL)
            {
                return new HpdPulseResult(HpdPulseStatus.Ok, port, err, $"hpd-pulsed(port_num={portNum},delay={clampedDelay}ms)");
            }
            return new HpdPulseResult(HpdPulseStatus.IoctlFailed, port, err, $"ioctl-failed(errno={err})");
        }
        finally
        {
            NativeClose(fd);
        }
    }

    public EdidVerifyPortReport VerifyPortEdid(string videoDevPath, int port)
    {
        if (!Compat.IsLinux() || string.IsNullOrEmpty(videoDevPath) || port < 1 || port > 4)
            return new EdidVerifyPortReport(port, false, "unknown", 0, 0, false, "unavailable");

        int fd = NativeOpen(videoDevPath, O_RDWR | O_NONBLOCK | O_CLOEXEC);
        if (fd < 0)
            return new EdidVerifyPortReport(port, false, "unknown", 0, 0, false, $"open-failed({Marshal.GetLastWin32Error()})");

        try
        {
            byte[] buf = new byte[256];
            fixed (byte* pBuf = buf)
            {
                var edid = new V4l2Edid32
                {
                    Pad = (uint)(port - 1),
                    StartBlock = 0,
                    Blocks = 2,
                    EdidPtr = (uint)(nuint)pBuf
                };
                int rc = NativeIoctlEdid(fd, VIDIOC_G_EDID, ref edid);
                if (rc != 0)
                    return new EdidVerifyPortReport(port, false, "unknown", 0, 0, false, $"g-edid-rc({Marshal.GetLastWin32Error()})");
            }

            // Check kernel-populated userspace buffer first, then fall back to dmesg parsing
            var dm = RunProcess("/bin/dmesg", Array.Empty<string>(), 2500);
            bool verifyOk = !string.IsNullOrEmpty(dm.Stdout) &&
                            dm.Stdout.Contains("EDID Verify --------------> [ OK ]", StringComparison.Ordinal);
            var fromBuf = ParseRawEdidBuffer(buf, port, verifyOk);
            if (fromBuf != null)
                return fromBuf;
            return ParseDmesgEdidReport(dm.Stdout, port);
        }
        finally
        {
            NativeClose(fd);
        }
    }

    internal static EdidVerifyPortReport? ParseRawEdidBuffer(byte[]? buf, int logicalPort, bool verifyOkInDmesg)
    {
        if (buf == null || buf.Length < 256)
            return null;
        if (buf[0] != 0x00 || buf[1] != 0xFF || buf[2] != 0xFF || buf[3] != 0xFF ||
            buf[4] != 0xFF || buf[5] != 0xFF || buf[6] != 0xFF || buf[7] != 0x00)
            return null;
        byte extFlag = buf[0x7E];
        byte b1DtdOff = buf[128 + 2];
        string mode = (extFlag >= 0x03 && b1DtdOff >= 0x70) ? "2.1FS"
            : (b1DtdOff < 0x70 ? "2.0" : (extFlag >= 0x03 ? "2.1FS" : "2.0"));
        return new EdidVerifyPortReport(logicalPort, true, mode, extFlag, b1DtdOff, verifyOkInDmesg, "");
    }

    /// <summary>
    /// Parses Samsung PontusM hdmi_switch_vidioc_g_edid dmesg output for a logical port (1..4 -> physical Port[3..0]).
    /// Exposed internally for deterministic host unit tests.
    /// </summary>
    internal static EdidVerifyPortReport ParseDmesgEdidReport(string dmesgText, int logicalPort)
    {
        if (string.IsNullOrEmpty(dmesgText))
            return new EdidVerifyPortReport(logicalPort, false, "unknown", 0, 0, false, "dmesg-empty");

        bool verifyOk = dmesgText.Contains("EDID Verify --------------> [ OK ]", StringComparison.Ordinal);
        int physPort = 4 - logicalPort; // PontusM verified live mapping: HDMI 1..4 -> Port[3..0]
        string marker = $"Port [{physPort}] ReadEDID is Success!";
        int idx = dmesgText.LastIndexOf(marker, StringComparison.Ordinal);
        if (idx < 0)
            return new EdidVerifyPortReport(logicalPort, false, "unknown", 0, 0, verifyOk, "read-marker-not-found");

        string tail = dmesgText.Substring(idx + marker.Length);
        var hdrMatch = Regex.Match(tail, @"(?i)\b00\s+ff\s+ff\s+ff\s+ff\s+ff\s+ff\s+00\b");
        if (!hdrMatch.Success)
        {
            // PontusM retail kernels omit raw hex dump on VIDIOC_G_EDID but emit a structured summary on EdidTask load:
            // "[HDMIRX][Port3] EDID : is_header_valid(1) is_checksum_valid(1) ext_blk(3) ..."
            var sumMatches = Regex.Matches(
                dmesgText,
                $@"\[HDMIRX\]\[Port{physPort}\]\s+EDID\s*:\s*is_header_valid\((\d+)\)\s+is_checksum_valid\((\d+)\)\s+ext_blk\((\d+)\)");
            if (sumMatches.Count > 0)
            {
                var m = sumMatches[sumMatches.Count - 1];
                bool hdrOk = m.Groups[1].Value == "1";
                bool csumOk = m.Groups[2].Value == "1";
                byte extBlk = byte.TryParse(m.Groups[3].Value, out byte eb) ? eb : (byte)0;
                if (hdrOk && csumOk)
                {
                    string summaryMode = extBlk >= 3 ? "2.1FS" : "2.0";
                    return new EdidVerifyPortReport(logicalPort, true, summaryMode, extBlk, 0, verifyOk, "");
                }
            }
            return new EdidVerifyPortReport(logicalPort, false, "unknown", 0, 0, verifyOk, "edid-header-not-found");
        }

        string hexRegion = tail.Substring(hdrMatch.Index);
        var bytes = new List<byte>(256);
        foreach (string line in hexRegion.Split('\n'))
        {
            if (bytes.Count >= 256) break;
            // Strip optional dmesg timestamp prefix "[ 1234.567890]" so decimal seconds never match as hex bytes
            string cleanLine = Regex.Replace(line, @"^\s*\[\s*\d+\.\d+\s*\]\s*", "");
            MatchCollection mc = Regex.Matches(cleanLine, @"(?<![0-9A-Za-z_])([0-9A-Fa-f]{2})(?![0-9A-Za-z_])");
            if (mc.Count < 8) continue;
            for (int i = 0; i < mc.Count && bytes.Count < 256; i++)
            {
                bytes.Add(Convert.ToByte(mc[i].Groups[1].Value, 16));
            }
        }
        if (bytes.Count < 256)
            return new EdidVerifyPortReport(logicalPort, false, "unknown", 0, 0, verifyOk, $"short-dump({bytes.Count})");

        byte extFlag = bytes[0x7E];
        byte b1DtdOff = bytes[128 + 2];
        // Live S90C signature: 2.1FS Block 1 DTD offset >= 0x75 (or extFlag == 3 with 2.1FS FRL VSDB); 2.0 is 0x69
        string mode = (extFlag >= 0x03 && b1DtdOff >= 0x70) ? "2.1FS"
            : (b1DtdOff < 0x70 ? "2.0" : (extFlag >= 0x03 ? "2.1FS" : "2.0"));

        return new EdidVerifyPortReport(logicalPort, true, mode, extFlag, b1DtdOff, verifyOk, "");
    }

    public bool TryAcquireCrossShardLock(int timeoutMs, out IDisposable? handle, out string error)
    {
        bool ok = CrossShardLock.TryAcquire(CrossShardLock.DefaultLockPath, timeoutMs, out var lk, out error);
        handle = lk;
        if (ok && Compat.IsLinux())
        {
            RunProcess("/usr/bin/chsmack", new[] { "-a", "_", CrossShardLock.DefaultLockPath }, 1000);
        }
        return ok;
    }

    public void SleepMs(int ms) => Thread.Sleep(Math.Max(0, ms));

    public PersistedEdidState? ReadPersistedState()
    {
        try
        {
            if (!File.Exists(StateFilePath)) return null;
            return JsonSerializer.Deserialize<PersistedEdidState>(File.ReadAllText(StateFilePath));
        }
        catch
        {
            return null;
        }
    }

    public void WritePersistedState(PersistedEdidState state)
    {
        try
        {
            Directory.CreateDirectory(WorkDir);
            string tmp = StateFilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(state));
            File.Move(tmp, StateFilePath, overwrite: true);
        }
        catch { }
    }

    public void DeletePersistedStateAndStaging()
    {
        try { if (File.Exists(StateFilePath)) File.Delete(StateFilePath); } catch { }
        try { if (Directory.Exists(StageDirPath)) Directory.Delete(StageDirPath, true); } catch { }
    }

    public bool IsKernelModuleLoaded(string modName)
    {
        if (!Compat.IsLinux() || string.IsNullOrEmpty(modName)) return false;
        try { return Directory.Exists("/sys/module/" + modName); } catch { return false; }
    }

    public bool TryLoadKernelModule(string modName, byte[] koBytes, out int errno)
    {
        errno = 0;
        if (!Compat.IsLinux() || string.IsNullOrEmpty(modName) || koBytes == null || koBytes.Length < 52)
        {
            errno = ERRNO_ENOSYS;
            return false;
        }
        string koPath = Path.Combine(WorkDir, $"{modName}-{Compat.ProcessId}.ko");
        try
        {
            Directory.CreateDirectory(WorkDir);
            File.WriteAllBytes(koPath, koBytes);
            int fd = NativeOpen(koPath, O_RDONLY | O_CLOEXEC);
            if (fd < 0)
            {
                errno = Marshal.GetLastWin32Error();
                return false;
            }
            int rc;
            try
            {
                rc = NativeSyscallFinitModule(SYS_finit_module, fd, "", 0);
                if (rc != 0) errno = Marshal.GetLastWin32Error();
            }
            finally
            {
                NativeClose(fd);
            }
            if (rc != 0 && errno == ERRNO_ENOSYS && File.Exists("/sbin/insmod"))
            {
                var sh = RunProcess("/sbin/insmod", new[] { koPath }, 5000);
                if (sh.Ok) { errno = 0; return true; }
                errno = 1;
                return false;
            }
            return rc == 0;
        }
        catch
        {
            errno = 5; // EIO
            return false;
        }
        finally
        {
            try { if (File.Exists(koPath)) File.Delete(koPath); } catch { }
        }
    }

    public bool TryUnloadKernelModule(string modName, out int errno)
    {
        errno = 0;
        if (!Compat.IsLinux() || !IsKernelModuleLoaded(modName)) return true;
        int rc = NativeSyscallDeleteModule(SYS_delete_module, modName, O_NONBLOCK);
        if (rc != 0)
        {
            errno = Marshal.GetLastWin32Error();
            if (errno == ERRNO_ENOSYS && File.Exists("/sbin/rmmod"))
            {
                var sh = RunProcess("/sbin/rmmod", new[] { modName }, 5000);
                if (sh.Ok) { errno = 0; return true; }
            }
            return false;
        }
        return true;
    }

    public bool TryResolveKernelModulePaths(out string cmacPath, out string sdpHdmiPath)
    {
        cmacPath = "";
        sdpHdmiPath = "";
        if (!Compat.IsLinux()) return false;
        try
        {
            string rel = "";
            if (File.Exists("/proc/sys/kernel/osrelease"))
                rel = File.ReadAllText("/proc/sys/kernel/osrelease").Trim();
            if (string.IsNullOrEmpty(rel))
            {
                var un = RunProcess("/bin/uname", new[] { "-r" }, 2000);
                if (un.Ok) rel = un.Stdout.Trim();
            }
            if (string.IsNullOrEmpty(rel)) return false;

            string[] roots = { $"/lib/modules/{rel}/kernel", $"/usr/lib/modules/{rel}/kernel" };
            foreach (string root in roots)
            {
                string c = Path.Combine(root, "crypto", "cmac.ko");
                if (string.IsNullOrEmpty(cmacPath) && File.Exists(c)) cmacPath = c;
                string s = Path.Combine(root, "soc", "sdp_hdmi.ko");
                if (string.IsNullOrEmpty(sdpHdmiPath) && File.Exists(s)) sdpHdmiPath = s;
            }
            return !string.IsNullOrEmpty(cmacPath) && !string.IsNullOrEmpty(sdpHdmiPath);
        }
        catch
        {
            return false;
        }
    }

    public SdpHdmiDiscoveryPlan DiscoverStage2Kernel(string cmacPath, string sdpHdmiPath) =>
        SdpHdmiDiscovery.DiscoverFromFiles(cmacPath, sdpHdmiPath, computeSha256: true);

    private static void CopyTree(string srcDir, string dstDir)
    {
        Directory.CreateDirectory(dstDir);
        foreach (string f in Directory.GetFiles(srcDir))
            File.Copy(f, Path.Combine(dstDir, Path.GetFileName(f)), overwrite: true);
        foreach (string d in Directory.GetDirectories(srcDir))
            CopyTree(d, Path.Combine(dstDir, Path.GetFileName(d)));
    }

    private sealed record ProcOut(bool Ok, int ExitCode, string Stdout, string Stderr);

    private static ProcOut RunProcess(string file, string[] args, int timeoutMs)
    {
        try
        {
            var psi = new ProcessStartInfo(file)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            for (int i = 0; i < args.Length; i++) psi.ArgumentList.Add(args[i]);
            using var p = Process.Start(psi);
            if (p == null) return new ProcOut(false, -1, "", "start-null");
            var tOut = p.StandardOutput.ReadToEndAsync();
            var tErr = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(); } catch { }
                return new ProcOut(false, -1, "", "timeout");
            }
            string so = tOut.Wait(500) ? tOut.Result : "";
            string se = tErr.Wait(500) ? tErr.Result : "";
            return new ProcOut(p.ExitCode == 0, p.ExitCode, so, se);
        }
        catch (Exception ex)
        {
            return new ProcOut(false, -1, "", ex.Message);
        }
    }
}
