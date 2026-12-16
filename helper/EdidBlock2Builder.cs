using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace LldvBridge;

public sealed record EdidBlock2PatchResult(
    bool Ok,
    bool Modified,
    string Reason,
    byte OrigB0ExtFlag,
    byte NewB0ExtFlag,
    byte OrigB2DtdOff,
    byte NewB2DtdOff,
    int PreservedDtdCount,
    int FreePadBefore,
    int FreePadAfter,
    bool All4ChecksumsValid);

public sealed record StagedEdidTreeResult(
    bool Ok,
    string Error,
    string StagedRootDir,
    string TreeSha256,
    int PatchedFileCount,
    IReadOnlyList<string> PatchedRelPaths);

/// <summary>
/// Pure managed CTA-861.3 Block 2 Dolby Vision VSVDB injector for Samsung /lib/firmware/hdmiedid.
/// Invariants:
///   1. NEVER modifies Block 1 (0x80..0xFF) — zero collision with vetro-audio-bridge Audio Data Blocks.
///   2. Strictly outputs 1024 UPPERCASE hex chars [0-9A-F] with ZERO trailing newline (required by EdidUtilLoadEDIDData).
///   3. Validates all 4 block checksums (sum &amp; 0xFF == 0) before accepting any output.
///   4. Optional Block 0 byte 0x7E promotion (0x01 -&gt; 0x03) ONLY when explicitly enabled for 2.0 mode.
/// </summary>
public static class EdidBlock2Builder
{
    public const int ExpectedEdidBytes = 512;
    public const int ExpectedHexChars = 1024;

    public static byte ComputeBlockChecksumSum(ReadOnlySpan<byte> block128)
    {
        int sum = 0;
        for (int i = 0; i < 128; i++) sum += block128[i];
        return (byte)(sum & 0xFF);
    }

    public static void FixBlockChecksum(Span<byte> block128)
    {
        int sum = 0;
        for (int i = 0; i < 127; i++) sum += block128[i];
        block128[127] = (byte)((-sum) & 0xFF);
    }

    public static bool ValidateAll4BlockChecksums(ReadOnlySpan<byte> edid512)
    {
        if (edid512.Length != ExpectedEdidBytes) return false;
        for (int blk = 0; blk < 4; blk++)
        {
            if (ComputeBlockChecksumSum(edid512.Slice(blk * 128, 128)) != 0)
                return false;
        }
        return true;
    }

    public static bool IsValidSamsungEdidHex(string text)
    {
        if (text == null || text.Length != ExpectedHexChars) return false;
        for (int i = 0; i < ExpectedHexChars; i++)
        {
            char c = text[i];
            if (!((c >= '0' && c <= '9') || (c >= 'A' && c <= 'F')))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Injects (or replaces an existing) 12-byte Dolby Vision VSVDB in Block 2 (offset 0x100..0x17F)
    /// while leaving Block 1 (0x80..0xFF) and Block 3 (0x180..0x1FF) 100% untouched.
    /// </summary>
    public static EdidBlock2PatchResult PatchBlock2InPlace(
        byte[] edid512,
        ReadOnlySpan<byte> vsvdb12,
        bool promoteExtFlagTo3 = false)
    {
        if (edid512 == null || edid512.Length != ExpectedEdidBytes)
            return new EdidBlock2PatchResult(false, false, "bad-edid-length", 0, 0, 0, 0, 0, 0, 0, false);

        if (vsvdb12.Length != VsvdbCodec.VsvdbLength ||
            vsvdb12[0] != VsvdbCodec.HeaderTag ||
            vsvdb12[1] != VsvdbCodec.ExtendedTagVsvdb ||
            vsvdb12[2] != VsvdbCodec.DolbyOui0 ||
            vsvdb12[3] != VsvdbCodec.DolbyOui1 ||
            vsvdb12[4] != VsvdbCodec.DolbyOui2)
        {
            return new EdidBlock2PatchResult(false, false, "invalid-vsvdb12", 0, 0, 0, 0, 0, 0, 0, false);
        }

        // Snapshot Block 1 so we can assert zero mutation
        byte[] block1Before = edid512.AsSpan(128, 128).ToArray();

        Span<byte> b0 = edid512.AsSpan(0, 128);
        Span<byte> b2 = edid512.AsSpan(256, 128);

        byte origExt = b0[0x7E];
        byte newExt = origExt;

        if (b2[0] != 0x02 || b2[1] != 0x03)
            return new EdidBlock2PatchResult(false, false, "block2-not-cta861", origExt, origExt, 0, 0, 0, 0, 0, false);

        byte origDtdOff = b2[2];
        if (origDtdOff < 4 || origDtdOff > 127)
            return new EdidBlock2PatchResult(false, false, "block2-bad-dtd-offset", origExt, origExt, origDtdOff, origDtdOff, 0, 0, 0, false);

        // Scan existing Block 2 DBCs (4..origDtdOff) to see if a Dolby VSVDB already exists
        int existingDolbyPos = -1;
        int existingDolbyTotalLen = 0;
        int pos = 4;
        while (pos < origDtdOff)
        {
            byte hdr = b2[pos];
            int tag = (hdr >> 5) & 0x07;
            int blen = hdr & 0x1F;
            if (pos + 1 + blen > origDtdOff)
                return new EdidBlock2PatchResult(false, false, "block2-corrupt-dbc", origExt, origExt, origDtdOff, origDtdOff, 0, 0, 0, false);

            if (tag == 7 && blen >= 4 &&
                b2[pos + 1] == VsvdbCodec.ExtendedTagVsvdb &&
                b2[pos + 2] == VsvdbCodec.DolbyOui0 &&
                b2[pos + 3] == VsvdbCodec.DolbyOui1 &&
                b2[pos + 4] == VsvdbCodec.DolbyOui2)
            {
                existingDolbyPos = pos;
                existingDolbyTotalLen = 1 + blen;
            }
            pos += 1 + blen;
        }
        if (pos != origDtdOff)
            return new EdidBlock2PatchResult(false, false, "block2-dbc-misaligned", origExt, origExt, origDtdOff, origDtdOff, 0, 0, 0, false);

        // Count existing 18-byte DTDs starting at origDtdOff
        int endOfDtds = origDtdOff;
        int dtdCount = 0;
        while (endOfDtds + 18 <= 127)
        {
            if (b2[endOfDtds] == 0 && b2[endOfDtds + 1] == 0)
                break;
            endOfDtds += 18;
            dtdCount++;
        }
        for (int z = endOfDtds; z < 127; z++)
        {
            if (b2[z] != 0)
                return new EdidBlock2PatchResult(false, false, "block2-nonzero-tail", origExt, origExt, origDtdOff, origDtdOff, dtdCount, 0, 0, false);
        }

        int freePadBefore = 127 - endOfDtds;
        int delta = existingDolbyPos >= 0 ? (vsvdb12.Length - existingDolbyTotalLen) : vsvdb12.Length;
        if (delta > freePadBefore)
            return new EdidBlock2PatchResult(false, false, "block2-insufficient-space", origExt, origExt, origDtdOff, origDtdOff, dtdCount, freePadBefore, freePadBefore, false);

        int newDtdOff = origDtdOff + delta;
        int dtdBytesLen = endOfDtds - origDtdOff;

        // Rebuild Block 2 cleanly into a 128-byte buffer
        byte[] nextB2 = new byte[128];
        nextB2[0] = b2[0];
        nextB2[1] = b2[1];
        nextB2[2] = (byte)newDtdOff;
        nextB2[3] = b2[3];

        int w = 4;
        if (existingDolbyPos >= 0)
        {
            // Copy DBCs before existing Dolby VSVDB
            int preLen = existingDolbyPos - 4;
            if (preLen > 0)
            {
                b2.Slice(4, preLen).CopyTo(nextB2.AsSpan(w, preLen));
                w += preLen;
            }
            // Write new 12-B Dolby VSVDB
            vsvdb12.CopyTo(nextB2.AsSpan(w, vsvdb12.Length));
            w += vsvdb12.Length;
            // Copy DBCs after existing Dolby VSVDB
            int afterStart = existingDolbyPos + existingDolbyTotalLen;
            int afterLen = origDtdOff - afterStart;
            if (afterLen > 0)
            {
                b2.Slice(afterStart, afterLen).CopyTo(nextB2.AsSpan(w, afterLen));
                w += afterLen;
            }
        }
        else
        {
            // Preserve any existing Block 2 DBCs, then append 12-B Dolby VSVDB
            int existingDbcLen = origDtdOff - 4;
            if (existingDbcLen > 0)
            {
                b2.Slice(4, existingDbcLen).CopyTo(nextB2.AsSpan(w, existingDbcLen));
                w += existingDbcLen;
            }
            vsvdb12.CopyTo(nextB2.AsSpan(w, vsvdb12.Length));
            w += vsvdb12.Length;
        }

        if (w != newDtdOff)
            return new EdidBlock2PatchResult(false, false, "block2-internal-offset-mismatch", origExt, origExt, origDtdOff, (byte)newDtdOff, dtdCount, freePadBefore, freePadBefore, false);

        // Copy preserved 18-byte DTDs
        if (dtdBytesLen > 0)
        {
            b2.Slice(origDtdOff, dtdBytesLen).CopyTo(nextB2.AsSpan(w, dtdBytesLen));
            w += dtdBytesLen;
        }
        // Remaining bytes w..126 stay 0x00, compute Block 2 checksum at 127
        FixBlockChecksum(nextB2);
        nextB2.CopyTo(b2);

        // Optional Block 0 Extension Flag promotion (ONLY when explicitly enabled for 2.0 mode!)
        if (promoteExtFlagTo3 && b0[0x7E] < 0x03)
        {
            b0[0x7E] = 0x03;
            newExt = 0x03;
            FixBlockChecksum(b0);
        }

        // Belt-and-suspenders invariant check: Block 1 must be 100% byte-for-byte identical
        if (!edid512.AsSpan(128, 128).SequenceEqual(block1Before))
            return new EdidBlock2PatchResult(false, false, "invariant-block1-mutated", origExt, newExt, origDtdOff, (byte)newDtdOff, dtdCount, freePadBefore, 127 - w, false);

        bool allValid = ValidateAll4BlockChecksums(edid512);
        if (!allValid)
            return new EdidBlock2PatchResult(false, false, "checksum-validation-failed", origExt, newExt, origDtdOff, (byte)newDtdOff, dtdCount, freePadBefore, 127 - w, false);

        return new EdidBlock2PatchResult(
            Ok: true,
            Modified: true,
            Reason: "ok",
            OrigB0ExtFlag: origExt,
            NewB0ExtFlag: newExt,
            OrigB2DtdOff: origDtdOff,
            NewB2DtdOff: (byte)newDtdOff,
            PreservedDtdCount: dtdCount,
            FreePadBefore: freePadBefore,
            FreePadAfter: 127 - w,
            All4ChecksumsValid: true);
    }

    public static string? PatchSamsungHexText(
        string stockHexText,
        ReadOnlySpan<byte> vsvdb12,
        bool promoteExtFlagTo3,
        out EdidBlock2PatchResult result)
    {
        if (!IsValidSamsungEdidHex(stockHexText) || !Compat.TryFromHexStrictUpper(stockHexText, out byte[] edid512))
        {
            result = new EdidBlock2PatchResult(false, false, "invalid-stock-hex-format", 0, 0, 0, 0, 0, 0, 0, false);
            return null;
        }
        result = PatchBlock2InPlace(edid512, vsvdb12, promoteExtFlagTo3);
        if (!result.Ok) return null;

        string outHex = Compat.ToHexUpper(edid512);
        if (!IsValidSamsungEdidHex(outHex))
        {
            result = new EdidBlock2PatchResult(false, false, "output-hex-invariant-failed", 0, 0, 0, 0, 0, 0, 0, false);
            return null;
        }
        return outHex;
    }

    /// <summary>
    /// Copies the stock /lib/firmware/hdmiedid directory into stageRoot (tmpfs), patches ONLY the configured
    /// ports (e.g. hdmi1, hdmi2, hdmi4 — never eARC unless explicitly included in ports) under 4K_1/2.1FS
    /// and 4K_1/2.0, validates every output file, and returns a deterministic SHA-256 fingerprint of the tree.
    /// </summary>
    public static StagedEdidTreeResult BuildStagedTree(
        string stockRootDir,
        string stageRootDir,
        IReadOnlyCollection<int> targetPorts,
        ReadOnlySpan<byte> vsvdb12,
        bool promote20ExtFlag)
    {
        if (string.IsNullOrEmpty(stockRootDir) || !Directory.Exists(stockRootDir))
            return new StagedEdidTreeResult(false, "stock-hdmiedid-missing", stageRootDir, "", 0, Array.Empty<string>());

        var portSet = new HashSet<int>();
        foreach (int p in targetPorts)
        {
            if (p >= 1 && p <= 4) portSet.Add(p);
        }
        if (portSet.Count == 0)
            return new StagedEdidTreeResult(false, "no-target-ports", stageRootDir, "", 0, Array.Empty<string>());

        string tmpStage = stageRootDir + ".build-" + Compat.ProcessId;
        try
        {
            if (Directory.Exists(tmpStage)) Directory.Delete(tmpStage, true);
            CopyDirectoryRecursive(stockRootDir, tmpStage);

            var patchedPaths = new List<string>();
            string[] modes = { "2.1FS", "2.0" };
            foreach (string mode in modes)
            {
                bool promote = mode == "2.0" && promote20ExtFlag;
                foreach (int port in portSet)
                {
                    string rel = Path.Combine("4K_1", mode, $"hdmi{port}");
                    string full = Path.Combine(tmpStage, rel);
                    if (!File.Exists(full)) continue;

                    string stockHex = File.ReadAllText(full, Encoding.ASCII);
                    string? patchedHex = PatchSamsungHexText(stockHex, vsvdb12, promote, out var pr);
                    if (!pr.Ok || patchedHex == null)
                        return new StagedEdidTreeResult(false, $"patch-failed({rel}:{pr.Reason})", stageRootDir, "", 0, Array.Empty<string>());

                    File.WriteAllText(full, patchedHex, Encoding.ASCII);
                    patchedPaths.Add(rel.Replace('\\', '/'));
                }
            }

            if (patchedPaths.Count == 0)
                return new StagedEdidTreeResult(false, "no-edid-files-patched", stageRootDir, "", 0, Array.Empty<string>());

            patchedPaths.Sort(StringComparer.Ordinal);
            string sha = ComputeTreeHash(tmpStage, patchedPaths);

            if (Directory.Exists(stageRootDir)) Directory.Delete(stageRootDir, true);
            Directory.Move(tmpStage, stageRootDir);

            return new StagedEdidTreeResult(true, "", stageRootDir, sha, patchedPaths.Count, patchedPaths);
        }
        catch (Exception ex)
        {
            try { if (Directory.Exists(tmpStage)) Directory.Delete(tmpStage, true); } catch { }
            return new StagedEdidTreeResult(false, "stage-exception:" + ex.Message, stageRootDir, "", 0, Array.Empty<string>());
        }
    }

    private static string ComputeTreeHash(string rootDir, IReadOnlyList<string> sortedRelPaths)
    {
        using var sha = SHA256.Create();
        for (int i = 0; i < sortedRelPaths.Count; i++)
        {
            string rel = sortedRelPaths[i];
            byte[] header = Encoding.UTF8.GetBytes(rel + "\0");
            sha.TransformBlock(header, 0, header.Length, null, 0);
            byte[] content = File.ReadAllBytes(Path.Combine(rootDir, rel.Replace('/', Path.DirectorySeparatorChar)));
            sha.TransformBlock(content, 0, content.Length, null, 0);
        }
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Compat.ToHexUpper(sha.Hash!).ToLowerInvariant();
    }

    private static void CopyDirectoryRecursive(string srcDir, string dstDir)
    {
        Directory.CreateDirectory(dstDir);
        foreach (string file in Directory.GetFiles(srcDir))
        {
            string name = Path.GetFileName(file);
            File.Copy(file, Path.Combine(dstDir, name), overwrite: true);
        }
        foreach (string sub in Directory.GetDirectories(srcDir))
        {
            string name = Path.GetFileName(sub);
            CopyDirectoryRecursive(sub, Path.Combine(dstDir, name));
        }
    }
}
