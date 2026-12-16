'use strict';

function buildDiagnosticsProbeCommand() {
    return 'echo "=== KERNEL ==="; uname -a 2>/dev/null; ' +
        'echo "=== SERVICES ==="; ' +
        'echo "lldv-bridge=$(systemctl is-active vetro-lldv-bridge.service 2>/dev/null || echo inactive)"; ' +
        'echo "audio-bridge=$(systemctl is-active vetro-audio-bridge.service 2>/dev/null || echo inactive)"; ' +
        'echo "=== MOUNTINFO ==="; grep "/hdmiedid " /proc/1/mountinfo 2>/dev/null || echo "(unmounted)"; ' +
        'echo "=== VIDEO_SWITCH ==="; grep -l "^hdmi_switch$" /sys/class/video4linux/video*/name 2>/dev/null || echo "(missing)"; ' +
        'echo "=== MODULES ==="; lsmod 2>/dev/null | grep -E "vldv_drm|vab_edid|sdp_hdmi|tztv_hdmi_switch" || true; ' +
        'echo "=== STATE ==="; cat /tmp/vetro-lldv-bridge/edid-state.json 2>/dev/null || echo "(none)"; ' +
        'echo "=== DMESG_EDID ==="; dmesg 2>/dev/null | grep -E "EDID Verify|SetHpdToggleWithTime|ReadEDID|EdidTask" | tail -n 25 || true';
}

function formatReport(info) {
    info = info || {};
    var lines = [
        'vetro-lldv-bridge diagnostics report',
        'version: ' + String(info.version || 'unknown'),
        'timestamp: ' + String(info.timestamp || new Date().toISOString()),
        'state: ' + String(info.state || 'unknown'),
        'preset: ' + String(info.preset || 'unknown'),
        'vsvdbHex: ' + String(info.vsvdbHex || ''),
        'drmInfoFrameHex: ' + String(info.drmInfoFrameHex || ''),
        'reloadCount: ' + String(info.reloadCount != null ? info.reloadCount : 0),
        'stage2State: ' + String(info.stage2State || 'off') + (info.stage2Reason ? ' (' + String(info.stage2Reason) + ')' : ''),
        'stage2ModuleLoaded: ' + String(Boolean(info.stage2ModuleLoaded)),
        'stage2FirmwareKey: ' + String(info.stage2FirmwareKey || ''),
        '',
        String(info.probeOutput || '')
    ];
    return lines.join('\n') + '\n';
}

module.exports = {
    buildDiagnosticsProbeCommand: buildDiagnosticsProbeCommand,
    formatReport: formatReport
};
