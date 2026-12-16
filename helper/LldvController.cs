using System;
using System.Collections.Generic;
using System.Linq;

namespace LldvBridge;

public sealed class LldvConfig
{
    public bool Enabled { get; set; } = false;
    public string Preset { get; set; } = "s90c-1000";
    public double CustomMaxNits { get; set; } = 1000.0;
    public double CustomMinNits { get; set; } = 0.005;
    public string ColorSpace { get; set; } = "dci-p3";
    public string InterfaceMode { get; set; } = "lldv-only";
    public int MaxCll { get; set; } = 1000;
    public int MaxFall { get; set; } = 400;
    public int[] TargetPorts { get; set; } = new[] { 1, 2, 4 };
    public int EarcPort { get; set; } = 3; // HDMI 3 on Samsung S90C (V4L2 port_num=2)
    public bool Promote20ExtFlag { get; set; } = false; // User choice: default false (2.1FS / Input Signal Plus only)
    public bool AutoHpd { get; set; } = true;           // User choice: default true (1x 1500ms on active non-eARC port)
    public int HpdDelayMs { get; set; } = 1500;
    public string DrmInfoFrameMode { get; set; } = "off"; // Stage 2 placeholder: "off" | "auto-lldv" | "force-hdr10"

    public DisplayProfile ToDisplayProfile() =>
        DisplayProfile.FromPreset(Preset, CustomMaxNits, CustomMinNits, ColorSpace, InterfaceMode, MaxCll, MaxFall);

    public int[] NormalizedNonEarcPorts()
    {
        var list = new List<int>();
        if (TargetPorts != null)
        {
            foreach (int p in TargetPorts)
            {
                if (p >= 1 && p <= 4 && p != EarcPort && p != 3 && !list.Contains(p))
                    list.Add(p);
            }
        }
        list.Sort();
        return list.ToArray();
    }

    public string EdidFingerprint()
    {
        var prof = ToDisplayProfile();
        byte[] vsvdb = VsvdbCodec.EncodeV2(prof);
        string ports = string.Join(",", NormalizedNonEarcPorts());
        return $"{Enabled}|{Compat.ToHexUpper(vsvdb)}|{ports}|{Promote20ExtFlag}";
    }
}

public sealed record LldvStatusSnapshot(
    bool Enabled,
    string State,                // "disabled" | "standby-wait" | "active" | "preflight-blocked" | "error"
    string Reason,
    bool Mounted,
    string AppliedTreeSha256,
    string VsvdbHex,
    string DrmInfoFrameHex,
    double TargetMaxNits,
    double TargetMinNits,
    string Preset,
    int[] TargetPorts,
    int EarcPort,
    bool Promote20ExtFlag,
    bool AutoHpd,
    int? ActivePort,
    int? PmState,
    int ReloadCount,
    string LastReloadUtc,
    bool ReloadSpiWarning,
    string LastHpdStatus,
    string DrmInfoFrameMode,
    bool Stage2ModuleLoaded,
    string ConfigFingerprint);

/// <summary>
/// Stage 1 zero-kmod EDID Block 2 &amp; HPD state machine with strict MICOM SPI wear protection,
/// standby safety, cross-shard flock synchronization, and hard eARC HPD blocking.
/// </summary>
internal sealed class LldvController
{
    public const double WakeSettleSeconds = 10.0;
    public const double MinReloadDebounceSeconds = 3.0;
    public const int EdidReloadSettleMs = 600;
    public const int ReloadSpiWarningThreshold = 20;
    public const string Stage2ModuleName = "vldv_drm";

    private readonly ILldvSysOps _sys;
    private string? _videoDev;
    private string _sdpGetPath = "";
    private string _sdpPutPath = "";
    private bool _preflightAttempted;
    private string _preflightError = "";

    private bool _mounted;
    private string _appliedTreeSha256 = "";
    private string _appliedConfigKey = "";
    private int _reloadCount;
    private DateTime _lastReloadUtc = DateTime.MinValue;
    private DateTime? _awakeSinceUtc;
    private readonly HashSet<int> _hpdRefreshedPorts = new();
    private string _lastHpdStatus = "none";
    private LldvStatusSnapshot _snapshot;

    public LldvController(ILldvSysOps? sys = null)
    {
        _sys = sys ?? new LinuxLldvSysOps();
        var persisted = _sys.ReadPersistedState();
        if (persisted != null)
        {
            _mounted = persisted.Mounted && _sys.IsFirmwareBindMounted();
            _appliedTreeSha256 = _mounted ? (persisted.AppliedTreeSha256 ?? "") : "";
            _appliedConfigKey = _mounted
                ? BuildEdidConfigKey(persisted.TargetPorts ?? Array.Empty<int>(), persisted.VsvdbHex ?? "", persisted.Promote20ExtFlag)
                : "";
            _reloadCount = Math.Max(0, persisted.ReloadCount);
            if (DateTime.TryParse(persisted.LastReloadUtc, out var dt))
                _lastReloadUtc = dt.ToUniversalTime();
        }
        _snapshot = BuildDisabledSnapshot(new LldvConfig());
    }

    public LldvStatusSnapshot Snapshot => _snapshot;
    public int ReloadCount => _reloadCount;
    public bool IsMounted => _mounted;

    public LldvStatusSnapshot Update(LldvConfig cfg, DateTime nowUtc, Func<bool>? isStopping = null)
    {
        var prof = cfg.ToDisplayProfile();
        byte[] vsvdb = VsvdbCodec.EncodeV2(prof);
        string vsvdbHex = Compat.ToHexUpper(vsvdb);
        byte[] drm27 = VsvdbCodec.BuildHdr10DrmInfoFrame27(prof);
        string drmHex = Compat.ToHexUpper(drm27);
        int[] ports = cfg.NormalizedNonEarcPorts();
        int? pmState = _sys.GetPmState();
        int? srcType = _sys.GetSourceType();
        int? activePort = (srcType.HasValue && srcType.Value >= 13 && srcType.Value <= 16)
            ? (srcType.Value - 12)
            : (int?)null;

        if (!cfg.Enabled)
        {
            if (_mounted || _sys.IsFirmwareBindMounted() || !string.IsNullOrEmpty(_appliedTreeSha256))
            {
                RestoreAll(pmState, activePort);
            }
            _awakeSinceUtc = null;
            _snapshot = BuildDisabledSnapshot(cfg, pmState, activePort, vsvdbHex, drmHex);
            return _snapshot;
        }

        if (isStopping != null && isStopping())
            return _snapshot;

        if (ports.Length == 0)
        {
            _snapshot = MakeSnapshot(cfg, prof, vsvdbHex, drmHex, ports, "preflight-blocked", "no-target-ports", activePort, pmState);
            return _snapshot;
        }

        // One-time preflight (video28 + sdp-hdmi PM paths)
        if (!_preflightAttempted)
        {
            _preflightAttempted = true;
            _videoDev = _sys.FindHdmiSwitchVideoDevice();
            if (string.IsNullOrEmpty(_videoDev))
                _preflightError = "hdmi-switch-video-dev-missing";
            else if (!_sys.TryGetSdpHdmiPmPaths(out _sdpGetPath, out _sdpPutPath))
                _preflightError = "sdp-hdmi-pm-sysfs-missing";
        }

        if (!string.IsNullOrEmpty(_preflightError))
        {
            _snapshot = MakeSnapshot(cfg, prof, vsvdbHex, drmHex, ports, "preflight-blocked", _preflightError, activePort, pmState);
            return _snapshot;
        }

        // Standby guard: NEVER touch sdp-hdmi/get, DATA_RELOAD, or HPD while pmState != 1!
        if (pmState != 1)
        {
            _awakeSinceUtc = null;
            string reason = pmState.HasValue ? $"standby(pm={pmState.Value})" : "pm-unknown";
            _snapshot = MakeSnapshot(cfg, prof, vsvdbHex, drmHex, ports, "standby-wait", reason, activePort, pmState);
            return _snapshot;
        }

        // Wake settle (10 s) before first hardware EDID reload after standby/boot
        if (!_awakeSinceUtc.HasValue)
            _awakeSinceUtc = nowUtc;

        string edidConfigKey = BuildEdidConfigKey(ports, vsvdbHex, cfg.Promote20ExtFlag);
        bool isMountedNow = _mounted && _sys.IsFirmwareBindMounted();
        bool needApply = !isMountedNow ||
                         string.IsNullOrEmpty(_appliedTreeSha256) ||
                         !string.Equals(edidConfigKey, _appliedConfigKey, StringComparison.Ordinal);

        if (needApply)
        {
            if ((nowUtc - _awakeSinceUtc.Value).TotalSeconds < WakeSettleSeconds && _reloadCount == 0 && !isMountedNow)
            {
                _snapshot = MakeSnapshot(cfg, prof, vsvdbHex, drmHex, ports, "standby-wait", "wake-settle", activePort, pmState);
                return _snapshot;
            }
            if (_lastReloadUtc != DateTime.MinValue &&
                (nowUtc - _lastReloadUtc).TotalSeconds < MinReloadDebounceSeconds)
            {
                _snapshot = MakeSnapshot(cfg, prof, vsvdbHex, drmHex, ports, "active", "reload-debounced", activePort, pmState);
                return _snapshot;
            }

            if (isStopping != null && isStopping())
                return _snapshot;

            string? applyErr = ApplyConfigUnderLock(cfg, prof, vsvdb, vsvdbHex, ports, edidConfigKey, isMountedNow, activePort, nowUtc);
            if (!string.IsNullOrEmpty(applyErr))
            {
                _snapshot = MakeSnapshot(cfg, prof, vsvdbHex, drmHex, ports, "error", applyErr, activePort, pmState);
                return _snapshot;
            }
        }
        else if (cfg.AutoHpd && activePort.HasValue &&
                 ports.Contains(activePort.Value) &&
                 activePort.Value != cfg.EarcPort &&
                 activePort.Value != 3 &&
                 !_hpdRefreshedPorts.Contains(activePort.Value))
        {
            // One-shot auto-HPD when user switches to a configured HDMI source port for the first time after apply
            var hpdRes = TriggerManualHpd(activePort.Value, cfg.EarcPort, cfg.HpdDelayMs);
            if (hpdRes.Status == HpdPulseStatus.Ok || hpdRes.Status == HpdPulseStatus.BlockedEarc)
                _hpdRefreshedPorts.Add(activePort.Value);
        }

        string activeReason = activePort.HasValue && ports.Contains(activePort.Value)
            ? $"hdmi{activePort.Value}"
            : "armed";

        _snapshot = MakeSnapshot(cfg, prof, vsvdbHex, drmHex, ports, "active", activeReason, activePort, pmState);
        return _snapshot;
    }

    private static string BuildEdidConfigKey(int[] ports, string vsvdbHex, bool promote20ExtFlag)
    {
        return string.Join(",", ports) + "|" + (vsvdbHex ?? "") + "|" + (promote20ExtFlag ? "1" : "0");
    }

    private string? ApplyConfigUnderLock(
        LldvConfig cfg,
        DisplayProfile prof,
        byte[] vsvdb,
        string vsvdbHex,
        int[] ports,
        string edidConfigKey,
        bool wasMounted,
        int? activePort,
        DateTime nowUtc)
    {
        if (!_sys.TryAcquireCrossShardLock(CrossShardLock.DefaultTimeoutMs, out var lk, out string lockErr))
            return string.IsNullOrEmpty(lockErr) ? "edid-lock-timeout" : lockErr;

        using (lk)
        {
            // Never delete/recreate StageDirPath while /lib/firmware/hdmiedid is still bind-mounted to it (avoids //deleted mount)
            if (wasMounted || _sys.IsFirmwareBindMounted())
            {
                _sys.UnmountFirmwareDir(out _);
                _mounted = _sys.IsFirmwareBindMounted();
            }

            if (!_sys.EnsureStockSnapshot(out string stockDir, out string snapErr))
                return snapErr;

            var staged = _sys.BuildStagedEdidTree(stockDir, ports, vsvdb, cfg.Promote20ExtFlag);
            if (!staged.Ok)
                return staged.Error;

            if (!_sys.BindMountStagedTree(staged.StagedRootDir, out string mntErr))
                return "bind-mount-failed:" + mntErr;

            _mounted = true;

            bool treeChanged = !string.Equals(staged.TreeSha256, _appliedTreeSha256, StringComparison.Ordinal);
            if (!wasMounted || treeChanged)
            {
                if (!RunGuardedDataReloadAndOptionalHpd(
                    activePort: cfg.AutoHpd && activePort.HasValue && ports.Contains(activePort.Value) ? activePort : null,
                    earcPort: cfg.EarcPort,
                    hpdDelayMs: cfg.HpdDelayMs,
                    out string reloadErr,
                    out bool hpdDone))
                {
                    // Roll back mount cleanly on reload failure so TV never sits in half-applied state
                    _sys.UnmountFirmwareDir(out _);
                    _mounted = _sys.IsFirmwareBindMounted();
                    return reloadErr;
                }

                _appliedTreeSha256 = staged.TreeSha256;
                _reloadCount++;
                _lastReloadUtc = nowUtc;
                _hpdRefreshedPorts.Clear();
                if (hpdDone && activePort.HasValue)
                    _hpdRefreshedPorts.Add(activePort.Value);
            }

            _appliedConfigKey = edidConfigKey;

            _sys.WritePersistedState(new PersistedEdidState
            {
                Mounted = true,
                AppliedTreeSha256 = _appliedTreeSha256,
                PresetId = prof.PresetId,
                VsvdbHex = vsvdbHex,
                ReloadCount = _reloadCount,
                LastReloadUtc = nowUtc.ToString("O"),
                TargetPorts = ports,
                Promote20ExtFlag = cfg.Promote20ExtFlag
            });
            return null;
        }
    }

    public HpdPulseResult TriggerManualHpd(int port, int earcPort = 3, int delayMs = 1500)
    {
        if (port < 1 || port > 4)
            return RecordHpd(new HpdPulseResult(HpdPulseStatus.InvalidPort, port, 0, "invalid-port"));

        // Layer 1 controller guard: hard block HDMI 3 / eARC before touching lock or PM
        if (port == earcPort || port == 3)
            return RecordHpd(new HpdPulseResult(HpdPulseStatus.BlockedEarc, port, 0, "hpd-blocked-earc"));

        if (_sys.GetPmState() != 1)
            return RecordHpd(new HpdPulseResult(HpdPulseStatus.StandbyBlocked, port, 0, "pm-not-awake"));

        string? vid = _videoDev ?? _sys.FindHdmiSwitchVideoDevice();
        if (string.IsNullOrEmpty(vid))
            return RecordHpd(new HpdPulseResult(HpdPulseStatus.DeviceMissing, port, 0, "hdmi-switch-video-dev-missing"));

        string getP = _sdpGetPath;
        string putP = _sdpPutPath;
        if (string.IsNullOrEmpty(getP) || string.IsNullOrEmpty(putP))
        {
            if (!_sys.TryGetSdpHdmiPmPaths(out getP, out putP))
                return RecordHpd(new HpdPulseResult(HpdPulseStatus.PmGetFailed, port, 0, "sdp-hdmi-pm-sysfs-missing"));
        }

        if (!_sys.TryAcquireCrossShardLock(CrossShardLock.DefaultTimeoutMs, out var lk, out string lockErr))
            return RecordHpd(new HpdPulseResult(HpdPulseStatus.LockTimeout, port, 0, lockErr));

        using (lk)
        {
            if (!_sys.WriteSysfsOne(getP))
                return RecordHpd(new HpdPulseResult(HpdPulseStatus.PmGetFailed, port, 0, "sdp-hdmi-get-failed"));

            try
            {
                return RecordHpd(_sys.IoctlHpdToggle(vid, port, earcPort, delayMs));
            }
            finally
            {
                ReleaseSdpHdmiPm(putP);
            }
        }
    }

    private HpdPulseResult RecordHpd(HpdPulseResult r)
    {
        _lastHpdStatus = $"{r.Status}:hdmi{r.Port}:{r.Detail}";
        return r;
    }

    private bool RunGuardedDataReloadAndOptionalHpd(
        int? activePort,
        int earcPort,
        int hpdDelayMs,
        out string error,
        out bool hpdDone)
    {
        error = "";
        hpdDone = false;

        if (string.IsNullOrEmpty(_videoDev))
            _videoDev = _sys.FindHdmiSwitchVideoDevice();
        if (string.IsNullOrEmpty(_videoDev))
        {
            error = "hdmi-switch-video-dev-missing";
            return false;
        }
        if (string.IsNullOrEmpty(_sdpGetPath) || string.IsNullOrEmpty(_sdpPutPath))
        {
            if (!_sys.TryGetSdpHdmiPmPaths(out _sdpGetPath, out _sdpPutPath))
            {
                error = "sdp-hdmi-pm-sysfs-missing";
                return false;
            }
        }
        if (!_sys.WriteSysfsOne(_sdpGetPath))
        {
            error = "sdp-hdmi-get-failed";
            return false;
        }

        try
        {
            if (!_sys.IoctlEdidDataReload(_videoDev, out int reloadErrno))
            {
                error = $"data-reload-failed(errno={reloadErrno})";
                return false;
            }
            _sys.SleepMs(EdidReloadSettleMs);

            if (activePort.HasValue && activePort.Value >= 1 && activePort.Value <= 4 &&
                activePort.Value != earcPort && activePort.Value != 3)
            {
                var hpdRes = RecordHpd(_sys.IoctlHpdToggle(_videoDev, activePort.Value, earcPort, hpdDelayMs));
                hpdDone = hpdRes.Status == HpdPulseStatus.Ok;
            }
            return true;
        }
        finally
        {
            ReleaseSdpHdmiPm(_sdpPutPath);
        }
    }

    private void ReleaseSdpHdmiPm(string putPath)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (_sys.WriteSysfsOne(putPath)) break;
            _sys.SleepMs(50);
        }
    }

    public bool RestoreAll(int? prePmState = null, int? preActivePort = null, int earcPort = 3)
    {
        bool ok = true;

        // Unload Stage 2 module if present
        if (_sys.IsKernelModuleLoaded(Stage2ModuleName))
        {
            if (!_sys.TryUnloadKernelModule(Stage2ModuleName, out _)) ok = false;
        }

        bool wasMounted = _mounted || _sys.IsFirmwareBindMounted() || !string.IsNullOrEmpty(_appliedTreeSha256);
        if (!wasMounted)
        {
            _sys.DeletePersistedStateAndStaging();
            return ok;
        }

        int? pmState = prePmState ?? _sys.GetPmState();
        int? srcType = _sys.GetSourceType();
        int? activePort = preActivePort ?? ((srcType.HasValue && srcType.Value >= 13 && srcType.Value <= 16) ? (srcType.Value - 12) : (int?)null);

        if (_sys.TryAcquireCrossShardLock(CrossShardLock.DefaultTimeoutMs, out var lk, out _))
        {
            using (lk)
            {
                if (!_sys.UnmountFirmwareDir(out _))
                    ok = false;
                _mounted = _sys.IsFirmwareBindMounted();

                // Only call DATA_RELOAD when awake (pmState == 1) and firmware is cleanly unmounted!
                if (!_mounted && pmState == 1)
                {
                    if (RunGuardedDataReloadAndOptionalHpd(
                        activePort: (activePort.HasValue && activePort.Value != earcPort && activePort.Value != 3) ? activePort : null,
                        earcPort: earcPort,
                        hpdDelayMs: 1500,
                        out _,
                        out _))
                    {
                        _reloadCount++;
                        _lastReloadUtc = DateTime.UtcNow;
                    }
                    else
                    {
                        ok = false;
                    }
                }
            }
        }
        else
        {
            // Lock timeout during emergency restore: still attempt pure RAM umount
            if (!_sys.UnmountFirmwareDir(out _)) ok = false;
            _mounted = _sys.IsFirmwareBindMounted();
            ok = false;
        }

        _appliedTreeSha256 = "";
        _appliedConfigKey = "";
        _hpdRefreshedPorts.Clear();
        _sys.DeletePersistedStateAndStaging();
        return ok;
    }

    public static bool RestoreFromDiskStateIfNeeded(ILldvSysOps? sysOverride = null)
    {
        var sys = sysOverride ?? new LinuxLldvSysOps();
        bool modLoaded = sys.IsKernelModuleLoaded(Stage2ModuleName);
        bool mounted = sys.IsFirmwareBindMounted();
        var persisted = sys.ReadPersistedState();
        if (!modLoaded && !mounted && persisted == null)
            return true;

        var ctrl = new LldvController(sys);
        return ctrl.RestoreAll();
    }

    private LldvStatusSnapshot BuildDisabledSnapshot(LldvConfig cfg, int? pmState = null, int? activePort = null, string? vsvdbHex = null, string? drmHex = null)
    {
        var prof = cfg.ToDisplayProfile();
        return MakeSnapshot(
            cfg,
            prof,
            vsvdbHex ?? Compat.ToHexUpper(VsvdbCodec.EncodeV2(prof)),
            drmHex ?? Compat.ToHexUpper(VsvdbCodec.BuildHdr10DrmInfoFrame27(prof)),
            cfg.NormalizedNonEarcPorts(),
            "disabled",
            "off",
            activePort,
            pmState);
    }

    private LldvStatusSnapshot MakeSnapshot(
        LldvConfig cfg,
        DisplayProfile prof,
        string vsvdbHex,
        string drmHex,
        int[] ports,
        string state,
        string reason,
        int? activePort,
        int? pmState)
    {
        return new LldvStatusSnapshot(
            Enabled: cfg.Enabled,
            State: state,
            Reason: reason,
            Mounted: _mounted,
            AppliedTreeSha256: _appliedTreeSha256,
            VsvdbHex: vsvdbHex,
            DrmInfoFrameHex: drmHex,
            TargetMaxNits: prof.MaxNits,
            TargetMinNits: prof.MinNits,
            Preset: prof.PresetId,
            TargetPorts: ports,
            EarcPort: cfg.EarcPort,
            Promote20ExtFlag: cfg.Promote20ExtFlag,
            AutoHpd: cfg.AutoHpd,
            ActivePort: activePort,
            PmState: pmState,
            ReloadCount: _reloadCount,
            LastReloadUtc: _lastReloadUtc == DateTime.MinValue ? "" : _lastReloadUtc.ToString("O"),
            ReloadSpiWarning: _reloadCount > ReloadSpiWarningThreshold,
            LastHpdStatus: _lastHpdStatus,
            DrmInfoFrameMode: cfg.DrmInfoFrameMode,
            Stage2ModuleLoaded: _sys.IsKernelModuleLoaded(Stage2ModuleName),
            ConfigFingerprint: cfg.EdidFingerprint());
    }
}
