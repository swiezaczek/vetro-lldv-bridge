# Changelog

## Unreleased — Stage 2 picture-chip PQ

### Added
- `vldv_pq.ko` (`kmod/vldv_pq.c`), loaded with `vldv_drm.ko` in `auto-lldv` mode. PontusM's picture chip reads HDMI packets itself, so without an HDR10 packet on the wire it processed LLDV as SDR. The module selects the chip's TV-supplied PQ mode while LLDV is arriving, with the peak taken from the encoded VSVDB. Registers only.

## v0.1.0-beta.1 (2026-12-16) — Stage 1 Zero-Kmod EDID Block 2 & HPD Release

### Added
- **Standalone Vetro Shard (`lldv-bridge`)**: independent `.vplugin` bundle (`~103 KB / 528 KB` budget), own transient systemd unit (`vetro-lldv-bridge.service`), own Dashboard UI & Control Center card, zero coupling to `muse-server` / ALSA / `.avoc.db`.
- **100% RAM-only Zero-Kmod EDID Block 2 Injection**:
  - Mounts staged `/tmp/vetro-lldv-bridge/hdmiedid` over `/lib/firmware/hdmiedid` in PID 1 mount namespace (`nsenter -t 1 -m -- mount --bind`) and reloads via `VIDIOC_S_CTRL DATA_RELOAD` (`0x00A009CF`) on `/dev/video28`.
  - Strict CTA-861.3 Block 2 (`0x100..0x17F`) 12-byte Dolby Vision v2 LLDV VSVDB (`EB 01 46 D0 00 ...`) matching `v4l-utils/edid-decode` bitfields, shifting 6×18 B DTDs intact in `2.1FS`, outputting strictly 1024 UPPERCASE hex chars `[0-9A-F]` with zero newline and validated 4-block checksums.
  - Presets for Samsung QD-OLED (`s90c-1000` default `1000 nit / 0.005 nit / DCI-P3 / LLDV-only`, `s90c-1100`, `s90c-1300`, `s90c-1500`, `custom`) + synchronized 27-byte CTA-861.3 HDR10 DRM InfoFrame metadata builder ready for Stage 2.
  - `promote20ExtFlag` defaults to `false` (targets `2.1FS` / Input Signal Plus ports by default to keep legacy HDMI 2.0 devices clean, with optional UI toggle and live `2.0` mode detection banner).
- **Zero-Kmod HPD Pulse & 3-Layer Hard eARC Guard**:
  - Triggers `VIDIOC_S_EXT_CTRLS` (`0x00A009C7`, `1500 ms`) automatically once on the active non-eARC source port (`HDMI 1/2/4`) plus manual per-port HPD buttons.
  - Hard-blocks **HDMI 3 eARC (`port_num=2`)** across config/HTTP API (`HTTP 400 hpd-blocked-earc`), C# controller, and C# ioctl gate.
- **MICOM SPI Wear Protection & Crash-Safe Teardown**:
  - Zero `DATA_RELOAD` in the poll loop (fires strictly on effective EDID hash transitions with `3 s` debounce and SPI session counter warning).
  - Standby guard (`pmState == 1` + `10 s` wake settle), strict `sdp-hdmi/get..put` `try/finally`, and UEP-safe signed `/bin/sh -c` `ExecStopPost` rollback with `/tmp/vldv.ok` clean-stop sentinel.
- **Coexistence with `vetro-audio-bridge`**:
  - Kernel advisory `flock(2)` synchronization on `/tmp/vetro-hdmi-edid.lock` and strict Block 1 (audio) vs Block 2 (DV VSVDB) orthogonality.

### Fixed (Live Samsung QE65S90CATXXH Verification)
- Avoided rebuilding the mounted `/tmp/vetro-lldv-bridge/hdmiedid` directory during steady state (`//deleted` prevention in PID 1 `mountinfo`).
- Parsed PontusM `VIDIOC_G_EDID` summary/dump cleanly in `POST /verify` (`readOk: true, 2.1FS` verified on HDMI 1/2/4 with full 1:1 stock rollback).
