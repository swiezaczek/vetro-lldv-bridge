using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;

namespace LldvBridge;

internal static class Program
{
    private const string ConfigPath = LinuxLldvSysOps.WorkDir + "/config.json";
    private const string ParentPidPath = LinuxLldvSysOps.WorkDir + "/parent.pid";
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private static volatile bool _stopping;

    public static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { ok = false, error = "missing-command" }, JsonOpts));
            return 1;
        }

        string cmd = args[0];
        if (cmd == "--encode-vsvdb")
            return RunEncodeVsvdb(args);
        if (cmd == "--restore-only")
            return RunRestoreOnly();
        if (cmd == "--verify")
            return RunVerify(args);
        if (cmd == "--stage2-preflight")
            return RunStage2Preflight(args);
        if (cmd == "--hpd")
            return RunManualHpd(args);
        if (cmd == "--watch")
            return RunWatch(args);

        Console.WriteLine(JsonSerializer.Serialize(new { ok = false, error = "unknown-command", cmd }, JsonOpts));
        return 1;
    }

    private static int RunEncodeVsvdb(string[] args)
    {
        var cfg = LoadConfigFromFileOrDefault();
        string? preset = GetArgValue(args, "--preset");
        if (!string.IsNullOrEmpty(preset)) cfg.Preset = preset;
        if (double.TryParse(GetArgValue(args, "--max-nits"), out double maxN)) cfg.CustomMaxNits = maxN;
        if (double.TryParse(GetArgValue(args, "--min-nits"), out double minN)) cfg.CustomMinNits = minN;
        string? cs = GetArgValue(args, "--colorspace");
        if (!string.IsNullOrEmpty(cs)) cfg.ColorSpace = cs;

        var prof = cfg.ToDisplayProfile();
        byte[] vsvdb = VsvdbCodec.EncodeV2(prof);
        var dec = VsvdbCodec.DecodeV2(vsvdb);
        byte[] drm27 = VsvdbCodec.BuildHdr10DrmInfoFrame27(prof);

        Console.WriteLine(JsonSerializer.Serialize(new
        {
            ok = true,
            preset = prof.PresetId,
            vsvdbHex = Compat.ToHexUpper(vsvdb),
            drmInfoFrameHex = Compat.ToHexUpper(drm27),
            decoded = dec
        }, JsonOpts));
        return 0;
    }

    private static int RunRestoreOnly()
    {
        bool ok = LldvController.RestoreFromDiskStateIfNeeded();
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            ok,
            mounted = new LinuxLldvSysOps().IsFirmwareBindMounted(),
            message = ok ? "restored-stock" : "restore-incomplete"
        }, JsonOpts));
        return ok ? 0 : 1;
    }

    private static int RunVerify(string[] args)
    {
        var sys = new LinuxLldvSysOps();
        var cfg = LoadConfigFromFileOrDefault();
        string? vid = sys.FindHdmiSwitchVideoDevice();
        bool mounted = sys.IsFirmwareBindMounted();
        var ports = cfg.NormalizedNonEarcPorts();
        var reports = new List<EdidVerifyPortReport>();

        if (!string.IsNullOrEmpty(vid) && sys.GetPmState() == 1 &&
            sys.TryGetSdpHdmiPmPaths(out string getP, out string putP))
        {
            if (sys.TryAcquireCrossShardLock(CrossShardLock.DefaultTimeoutMs, out var lk, out _))
            {
                using (lk)
                {
                    if (sys.WriteSysfsOne(getP))
                    {
                        try
                        {
                            foreach (int p in ports)
                                reports.Add(sys.VerifyPortEdid(vid, p));
                        }
                        finally
                        {
                            for (int a = 0; a < 3; a++)
                            {
                                if (sys.WriteSysfsOne(putP)) break;
                                sys.SleepMs(50);
                            }
                        }
                    }
                }
            }
        }

        Console.WriteLine(JsonSerializer.Serialize(new
        {
            ok = true,
            mounted,
            videoDev = vid ?? "",
            pmState = sys.GetPmState(),
            stage2ModuleLoaded = sys.IsKernelModuleLoaded(LldvController.Stage2ModuleName),
            ports = reports
        }, JsonOpts));
        return 0;
    }

    private static int RunStage2Preflight(string[] args)
    {
        var sys = new LinuxLldvSysOps();
        string? cmacPath = GetArgValue(args, "--cmac");
        string? sdpPath = GetArgValue(args, "--sdp");

        if (string.IsNullOrEmpty(cmacPath) || string.IsNullOrEmpty(sdpPath))
        {
            if (!sys.TryResolveKernelModulePaths(out string autoCmac, out string autoSdp))
            {
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    ok = false,
                    reason = "kernel-modules-missing",
                    stage2ModuleLoaded = sys.IsKernelModuleLoaded(LldvController.Stage2ModuleName)
                }, JsonOpts));
                return 1;
            }
            if (string.IsNullOrEmpty(cmacPath)) cmacPath = autoCmac;
            if (string.IsNullOrEmpty(sdpPath)) sdpPath = autoSdp;
        }

        var plan = SdpHdmiDiscovery.DiscoverFromFiles(cmacPath, sdpPath, computeSha256: true);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            ok = plan.Ok,
            reason = plan.Ok ? "ready" : plan.FailClosedReason,
            firmwareKey = plan.FirmwareKey,
            vermagic = plan.Vermagic,
            socTopology = plan.SocTopology,
            stage2ModuleLoaded = sys.IsKernelModuleLoaded(LldvController.Stage2ModuleName),
            offsets = plan.Ok ? new
            {
                drmHookOff = $"0x{plan.DrmHookOff:x}",
                drmCopyPreambleOff = $"0x{plan.DrmCopyPreambleOff:x}",
                armCopyToUserCallOff = $"0x{plan.ArmCopyToUserCallOff:x}",
                hrxCoreFieldOff = $"0x{plan.HrxCoreFieldOff:x}",
                noDrmInfoOff = $"0x{plan.NoDrmInfoOff:x}",
                isStateNormalOff = $"0x{plan.IsStateNormalOff:x}",
                drmDataOff = $"0x{plan.DrmDataOff:x}",
                hdmiRegsOff = $"0x{plan.HdmiRegsOff:x}",
                portRegShift = plan.PortRegShift,
                vsifPb0RegOff = $"0x{plan.VsifPb0RegOff:x}",
                vsifPb1RegOff = $"0x{plan.VsifPb1RegOff:x}",
                hasIsOclGuard = plan.HasIsOclGuard,
                hrxIsOclOffset = $"0x{plan.HrxIsOclOffset:x}",
                hasEarcPortGuard = plan.HasEarcPortGuard,
                hrxEarcPortTotalOff = $"0x{plan.HrxEarcPortTotalOff:x}"
            } : null
        }, JsonOpts));
        return plan.Ok ? 0 : 1;
    }

    private static int RunManualHpd(string[] args)
    {
        if (args.Length < 2 || !int.TryParse(args[1], out int port))
        {
            Console.WriteLine(JsonSerializer.Serialize(new { ok = false, status = "InvalidPort", error = "port-required" }, JsonOpts));
            return 1;
        }
        var cfg = LoadConfigFromFileOrDefault();
        var ctrl = new LldvController();
        var res = ctrl.TriggerManualHpd(port, cfg.EarcPort, cfg.HpdDelayMs);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            ok = res.Status == HpdPulseStatus.Ok,
            status = res.Status.ToString(),
            port = res.Port,
            errno = res.Errno,
            detail = res.Detail
        }, JsonOpts));
        return res.Status == HpdPulseStatus.Ok ? 0 : 1;
    }

    private static int RunWatch(string[] args)
    {
        int parentPid = int.TryParse(GetArgValue(args, "--parent-pid"), out int pp) ? pp : 0;
        long parentStart = long.TryParse(GetArgValue(args, "--parent-start"), out long ps) ? ps : -1;
        int parentGraceSec = int.TryParse(GetArgValue(args, "--parent-grace-sec"), out int pg) ? Math.Max(15, pg) : 45;

        Console.CancelKeyPress += (_, e) => { e.Cancel = true; _stopping = true; };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { _stopping = true; };

        // Register SIGTERM handler via PosixSignalRegistration fallback (ProcessExit fires on SIGTERM in .NET Core 3.1)
        var sys = new LinuxLldvSysOps();
        var ctrl = new LldvController(sys);
        DateTime? parentMissingSince = null;
        string lastWrittenSnapJson = "";

        try
        {
            while (!_stopping)
            {
                var cfg = LoadConfigFromFileOrDefault();
                var snap = ctrl.Update(cfg, DateTime.UtcNow, () => _stopping);
                string json = JsonSerializer.Serialize(snap, JsonOpts);
                if (!string.Equals(json, lastWrittenSnapJson, StringComparison.Ordinal))
                {
                    WriteStatusAtomic(json);
                    lastWrittenSnapJson = json;
                }

                // Parent Vetro PID watchdog (auto-restore if vetrotvapp.svc disappears past grace window)
                if (parentPid > 1)
                {
                    RefreshParentInfo(ref parentPid, ref parentStart);
                    bool alive = IsParentAlive(parentPid, parentStart);
                    if (!alive)
                    {
                        parentMissingSince ??= DateTime.UtcNow;
                        if ((DateTime.UtcNow - parentMissingSince.Value).TotalSeconds >= parentGraceSec)
                            break;
                    }
                    else
                    {
                        parentMissingSince = null;
                    }
                }

                // Responsive 250 ms sleep slices (2s total poll cadence, zero DATA_RELOAD on unchanged config!)
                for (int i = 0; i < 8 && !_stopping; i++)
                    Thread.Sleep(250);
            }
        }
        finally
        {
            ctrl.RestoreAll();
            try { File.WriteAllText(LinuxLldvSysOps.CleanStopSentinelPath, "ok\n"); } catch { }
            WriteStatusAtomic(JsonSerializer.Serialize(ctrl.Snapshot, JsonOpts));
        }

        return 0;
    }

    private static LldvConfig LoadConfigFromFileOrDefault()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var parsed = JsonSerializer.Deserialize<LldvConfig>(File.ReadAllText(ConfigPath), JsonOpts);
                if (parsed != null) return parsed;
            }
        }
        catch { }
        return new LldvConfig();
    }

    private static void WriteStatusAtomic(string json)
    {
        try
        {
            Directory.CreateDirectory(LinuxLldvSysOps.WorkDir);
            string tmp = LinuxLldvSysOps.StatusFilePath + ".tmp";
            File.WriteAllText(tmp, json + "\n");
            File.Move(tmp, LinuxLldvSysOps.StatusFilePath, overwrite: true);
        }
        catch { }
    }

    private static void RefreshParentInfo(ref int pid, ref long startTicks)
    {
        try
        {
            if (!File.Exists(ParentPidPath)) return;
            string[] parts = File.ReadAllText(ParentPidPath).Trim().Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 1 && int.TryParse(parts[0], out int np) && np > 1)
            {
                pid = np;
                if (parts.Length >= 2 && long.TryParse(parts[1], out long ns))
                    startTicks = ns;
            }
        }
        catch { }
    }

    private static bool IsParentAlive(int pid, long expectedStartTicks)
    {
        if (!Compat.IsLinux() || pid <= 1) return true;
        string statPath = $"/proc/{pid}/stat";
        if (!File.Exists(statPath)) return false;
        if (expectedStartTicks <= 0) return true;
        try
        {
            string stat = File.ReadAllText(statPath);
            int rp = stat.LastIndexOf(')');
            if (rp < 0) return false;
            string[] fields = stat.Substring(rp + 2).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length > 19 && long.TryParse(fields[19], out long curTicks))
                return curTicks == expectedStartTicks;
        }
        catch { return false; }
        return true;
    }

    private static string? GetArgValue(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.Ordinal))
                return args[i + 1];
        }
        return null;
    }
}
