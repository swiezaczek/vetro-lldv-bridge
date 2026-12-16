using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;

namespace LldvBridge;

internal static class NativeVconf
{
    public const string PmStateKey = "memory/pm/state";
    public const string SourceTypeKey = "memory/system/source_type";

    [DllImport("libvconf.so.0", EntryPoint = "vconf_get_int", CallingConvention = CallingConvention.Cdecl)]
    private static extern int NativeVconfGetInt([MarshalAs(UnmanagedType.LPUTF8Str)] string key, out int intval);

    private static int _vconfUnavailable;

    public static int? TryGetPmState() => TryGetInt(PmStateKey);
    public static int? TryGetSourceType() => TryGetInt(SourceTypeKey);

    public static int? TryGetInt(string key)
    {
        if (!Compat.IsLinux()) return null;

        if (Volatile.Read(ref _vconfUnavailable) == 0)
        {
            try
            {
                if (NativeVconfGetInt(key, out int v) == 0)
                    return v;
            }
            catch (DllNotFoundException)
            {
                Volatile.Write(ref _vconfUnavailable, 1);
            }
            catch (EntryPointNotFoundException)
            {
                Volatile.Write(ref _vconfUnavailable, 1);
            }
            catch
            {
                return null;
            }
        }

        if (Volatile.Read(ref _vconfUnavailable) != 0)
        {
            string? outTxt = RunCommandCapture("/usr/bin/vconftool", new[] { "get", key }, 1000);
            if (!string.IsNullOrEmpty(outTxt))
                return ParseVconfInt(outTxt);
        }
        return null;
    }

    public static int? ParseVconfInt(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var m = Regex.Match(s, @"(?:value\s*=\s*|:\s*Int32:\s*|Int32:\s*)(-?\d+)\b", RegexOptions.IgnoreCase);
        return m.Success && int.TryParse(m.Groups[1].Value, out int v) ? v : null;
    }

    internal static string? RunCommandCapture(string fileName, string[] args, int timeoutMs)
    {
        try
        {
            var psi = new ProcessStartInfo(fileName)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            for (int i = 0; i < args.Length; i++)
                psi.ArgumentList.Add(args[i]);
            using var p = Process.Start(psi);
            if (p == null) return null;
            var tOut = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(); } catch { }
                return null;
            }
            return tOut.Wait(500) ? tOut.Result : null;
        }
        catch
        {
            return null;
        }
    }
}
