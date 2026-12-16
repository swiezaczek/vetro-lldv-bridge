# vetro-lldv-bridge

Independent Vetro Shard for Samsung Tizen 9 (`QE65S90CATXXH` / PontusM) HDMI video EDID spoofing & Dolby Vision Low-Latency (LLDV) management — designed to coexist cleanly alongside [`vetro-audio-bridge`](https://github.com/swiezaczek/vetro-audio-bridge).

## Architecture (Stage 1 — 100% Zero-Kmod, RAM-only)

- **Zero kernel modules (`insmod`):** uses PID 1 `mount --bind` over `/lib/firmware/hdmiedid` + V4L2 `VIDIOC_S_CTRL DATA_RELOAD` (`0x00A009CF`) + zero-kmod HPD pulse `VIDIOC_S_EXT_CTRLS` (`0x00A009C7`).
- **Orthogonal to `vetro-audio-bridge`:** modifies **only Block 2 (`0x100..0x17F`)** for the 12-byte Dolby Vision v2 LLDV VSVDB (`EB 01 46 D0 00 ...`), leaving Block 1 audio SADs 100% untouched. Synchronizes HDMI switch operations via kernel advisory `flock(2)` on `/tmp/vetro-hdmi-edid.lock`.
- **Hard eARC HPD Guard:** 3-layer block (config/API, C# controller, C# ioctl gate) prevents HPD pulses on HDMI 3 eARC (`port_num=2`).
- **MICOM SPI Protection:** triggers `DATA_RELOAD` strictly on effective EDID hash transitions (never in a polling loop), with standby guard (`pmState == 1`), `sdp-hdmi/get..put` `try/finally`, and UEP-safe `ExecStopPost` rollback.
- **2.0 vs 2.1FS (`Input Signal Plus`):** defaults `promote20ExtFlag = false` so 2.0 legacy devices remain unaffected; displays a diagnostic hint when a target port is in 2.0 mode.
- **S90C QD-OLED Presets:** `1000 nit / 0.005 nit / DCI-P3 / LLDV-only` default + `1100` / `1300` / `1500` / `Custom`, synced 1:1 with the 27-byte CTA-861.3 HDR10 DRM InfoFrame payload for Stage 2.

## Build & Offline Tests

```powershell
# Build & run C# unit/fixture tests
& "$env:USERPROFILE\.dotnet\dotnet.exe" run --project helper-tests\LldvBridge.Tests.csproj -c Release

# Build .vplugin bundle (validates against Vetro plugin-host.js & 528 KB budget)
node pack.cjs

# Run Node.js shard & bundle tests
node test.cjs
```
