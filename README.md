# vetro-lldv-bridge

Standalone [Vetro](https://github.com/andrearicci93/vetro) Shard for rooted Samsung Tizen 9 TVs (verified on **Samsung QE65S90CATXXH / PontusM**) providing **100% RAM-only, zero-kmod HDMI EDID Block 2 Dolby Vision v2 LLDV VSVDB spoofing** and **eARC-safe zero-kmod HPD pulses** — designed to coexist cleanly alongside [`vetro-audio-bridge`](https://github.com/swiezaczek/vetro-audio-bridge).

## Why a Separate Shard?

- **Clean separation of concerns:** `vetro-audio-bridge` owns the audio pipeline (`muse-server`, `mmpcmsink`, DSP, eARC passthrough Block 1 audio SADs), while `vetro-lldv-bridge` owns the HDMI video EDID / LLDV pipeline with its own dedicated `528 KB` Vetro `.vplugin` budget (`~103 KB` used in Stage 1).
- **Order-independent EDID coexistence:** `vetro-lldv-bridge` writes **only Block 2 (`0x100..0x17F`)** and never touches Block 1 (`0x80..0xFF`) audio data blocks. Both shards synchronize HDMI switch operations via kernel advisory `flock(2)` on `/tmp/vetro-hdmi-edid.lock`.

## Stage 1 Features (Verified Live on Samsung S90C)

- **100% Zero-Kmod, RAM-Only:** No `insmod`, no flash rootfs edits, no `.avoc.db` writes. Uses PID 1 `mount --bind` over `/lib/firmware/hdmiedid` + V4L2 `VIDIOC_S_CTRL DATA_RELOAD` (`0x00A009CF`) + `VIDIOC_S_EXT_CTRLS` HPD (`0x00A009C7`).
- **Bit-Exact Dolby Vision v2 LLDV VSVDB (`v4l-utils/edid-decode` parity):**
  - Default S90C QD-OLED preset: **`1000 nit / 0.005 nit / DCI-P3 / LLDV-only`** (`EB0146D000491B8088627697`) + presets **`1100 nit`**, **`1300 nit`**, **`1500 nit`**, and **`Custom`**.
  - Strictly preserves all 6×18 B DTDs in `4K_1/2.1FS/hdmi*`, enforces `^[0-9A-F]{1024}$` uppercase hex without trailing newline (required by Samsung `EdidUtilLoadEDIDData`), and validates all 4 block checksums.
- **3-Layer Hard eARC HPD Block:** HDMI 3 eARC (`port_num=2`) is unconditionally blocked from HPD pulses at the HTTP API (`HTTP 400 hpd-blocked-earc`), C# controller, and C# V4L2 ioctl layers.
- **HDMI `2.0` vs `2.1FS` (`Input Signal Plus`) Handling:** `promote20ExtFlag` defaults to `false` so legacy HDMI 2.0 devices remain untouched, while `POST /verify` (`VIDIOC_G_EDID`) reports active `2.0`/`2.1FS` mode per port.
- **MICOM SPI Flash Protection:** `DATA_RELOAD` runs strictly on effective EDID hash transitions (0 reloads while idle, `3 s` debounce, standby guard `pmState == 1`, strict `sdp-hdmi/get..put` `try/finally`, and UEP-safe `ExecStopPost` automatic rollback).

## Roadmap

- **Stage 1 (`v0.1.0-beta.1`, current):** Zero-kmod EDID Block 2 DV v2 LLDV VSVDB + zero-kmod eARC-safe HPD + `VIDIOC_G_EDID` verify.
- **Stage 2 (`feat/stage2-drm-infoframe`, upcoming):** Opt-in RAM-only `vldv_drm.ko` hook on `sdp_hdmi.ko` (`INFO_FRAME_DRM`) synthesizing synchronized 27-byte CTA-861.3 HDR10 PQ ST.2084 metadata (`EOTF=0x02`, `MaxMDL`/`MaxCLL`) automatically when Dolby Vision VSIF (`00-D0-46`, `Low_Latency=1`) is detected, plus optional custom HDR10 InfoFrame override.
  `auto-lldv` also loads `vldv_pq.ko` ([`kmod/vldv_pq.c`](kmod/vldv_pq.c)), which makes the picture chip decode PQ while LLDV is arriving. PontusM only. Rebuild it with `kmod/build.sh`.

## Installation (Vetro Dashboard)

1. Download `lldv-bridge-0.1.0-beta.1.vplugin` from [GitHub Releases](https://github.com/swiezaczek/vetro-lldv-bridge/releases).
2. Open the Vetro Dashboard on your TV (`http://<tv-ip>:8099`) → **Plugins / Shards** → install the `.vplugin` bundle.
3. Enable **Input Signal Plus** on the TV for your HDMI source port(s) (`HDMI 1`, `HDMI 2`, or `HDMI 4` — never `HDMI 3 eARC`), open **LLDV Bridge**, choose your luminance preset, and click **Apply Settings**.

## Local Build & Offline Tests

```powershell
# 1. Run C# helper & real S90C EDID fixture tests
& "$env:USERPROFILE\.dotnet\dotnet.exe" run --project helper-tests\LldvBridge.Tests.csproj -c Release

# 2. Build & validate .vplugin against Vetro plugin-host.js (528 KB budget)
node pack.cjs

# 3. Run Node.js ES5, API, safety & bundle tests
node test.cjs
```
