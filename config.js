'use strict';

var DEFAULTS = {
    enabled: false,
    preset: 's90c-1000',
    customMaxNits: 1000,
    customMinNits: 0.005,
    colorSpace: 'dci-p3',
    interfaceMode: 'lldv-only',
    maxCll: 1000,
    maxFall: 400,
    targetPorts: [1, 2, 4],
    earcPort: 3,
    promote20ExtFlag: false,
    autoHpd: true,
    hpdDelayMs: 1500,
    drmInfoFrameMode: 'off',
    drmLatchMs: 1000
};

var VALID_PRESETS = ['s90c-1000', 's90c-1100', 's90c-1300', 's90c-1500', 'custom'];
var VALID_COLOR_SPACES = ['dci-p3', 'bt2020'];
var VALID_INTERFACE_MODES = ['lldv-only', 'lldv-hdmi', 'std-lldv', 'std-lldv-hdmi'];
var VALID_DRM_MODES = ['off', 'auto-lldv', 'force-hdr10'];

function clampNumber(val, min, max, fallback) {
    var n = typeof val === 'number' ? val : Number(val);
    if (isNaN(n) || !isFinite(n)) return fallback;
    if (n < min) return min;
    if (n > max) return max;
    return n;
}

function isEarcPort(port, cfg) {
    var p = parseInt(port, 10);
    if (isNaN(p)) return false;
    var earc = cfg && typeof cfg.earcPort === 'number' ? cfg.earcPort : DEFAULTS.earcPort;
    // Hard safety guard: HDMI 3 (port 3, V4L2 port_num=2) is ALWAYS treated as eARC-protected on Samsung S90C
    return p === 3 || p === earc;
}

function normalizePorts(rawPorts, earcPort) {
    var src = Array.isArray(rawPorts) ? rawPorts : DEFAULTS.targetPorts;
    var out = [];
    for (var i = 0; i < src.length; i++) {
        var p = parseInt(src[i], 10);
        if (p >= 1 && p <= 4 && p !== 3 && p !== earcPort && out.indexOf(p) < 0) {
            out.push(p);
        }
    }
    out.sort(function (a, b) { return a - b; });
    return out;
}

function presetMaxNits(preset, customMaxNits) {
    if (preset === 's90c-1100') return 1100;
    if (preset === 's90c-1300') return 1300;
    if (preset === 's90c-1500') return 1500;
    if (preset === 'custom') return clampNumber(customMaxNits, 100, 4000, 1000);
    return 1000;
}

function normalize(raw) {
    raw = raw && typeof raw === 'object' ? raw : {};

    var preset = String(raw.preset || DEFAULTS.preset).toLowerCase();
    if (VALID_PRESETS.indexOf(preset) < 0) preset = DEFAULTS.preset;

    var colorSpace = String(raw.colorSpace || DEFAULTS.colorSpace).toLowerCase();
    if (VALID_COLOR_SPACES.indexOf(colorSpace) < 0) colorSpace = DEFAULTS.colorSpace;

    var interfaceMode = String(raw.interfaceMode || DEFAULTS.interfaceMode).toLowerCase();
    if (VALID_INTERFACE_MODES.indexOf(interfaceMode) < 0) interfaceMode = DEFAULTS.interfaceMode;

    var drmMode = String(raw.drmInfoFrameMode || DEFAULTS.drmInfoFrameMode).toLowerCase();
    if (VALID_DRM_MODES.indexOf(drmMode) < 0) drmMode = DEFAULTS.drmInfoFrameMode;

    // Hard lock earcPort to 3 unless explicitly valid 1..4 (3 is still always protected in isEarcPort)
    var earcPort = Math.round(clampNumber(
        raw.earcPort !== undefined ? raw.earcPort : DEFAULTS.earcPort,
        1, 4, DEFAULTS.earcPort
    ));

    var customMaxNits = Math.round(clampNumber(
        raw.customMaxNits !== undefined ? raw.customMaxNits : DEFAULTS.customMaxNits,
        100, 4000, DEFAULTS.customMaxNits
    ));
    var customMinNits = Math.round(clampNumber(
        raw.customMinNits !== undefined ? raw.customMinNits : DEFAULTS.customMinNits,
        0, 0.1, DEFAULTS.customMinNits
    ) * 10000) / 10000;

    var effMax = presetMaxNits(preset, customMaxNits);
    var maxCll = Math.round(clampNumber(
        raw.maxCll !== undefined ? raw.maxCll : effMax,
        0, 10000, effMax
    ));
    var maxFall = Math.round(clampNumber(
        raw.maxFall !== undefined ? raw.maxFall : Math.min(maxCll, 400),
        0, 10000, Math.min(maxCll, 400)
    ));

    var hpdDelayMs = Math.round(clampNumber(
        raw.hpdDelayMs !== undefined ? raw.hpdDelayMs : DEFAULTS.hpdDelayMs,
        500, 3000, DEFAULTS.hpdDelayMs
    ));
    var drmLatchMs = Math.round(clampNumber(
        raw.drmLatchMs !== undefined ? raw.drmLatchMs : DEFAULTS.drmLatchMs,
        200, 5000, DEFAULTS.drmLatchMs
    ));

    return {
        enabled: raw.enabled === true,
        preset: preset,
        customMaxNits: customMaxNits,
        customMinNits: customMinNits,
        colorSpace: colorSpace,
        interfaceMode: interfaceMode,
        maxCll: maxCll,
        maxFall: maxFall,
        targetPorts: normalizePorts(raw.targetPorts, earcPort),
        earcPort: earcPort,
        promote20ExtFlag: raw.promote20ExtFlag === true,
        autoHpd: raw.autoHpd !== false,
        hpdDelayMs: hpdDelayMs,
        drmInfoFrameMode: drmMode,
        drmLatchMs: drmLatchMs
    };
}

function presetForId(id) {
    if (id === 'preset.s90c1000') return { enabled: true, preset: 's90c-1000', maxCll: 1000, maxFall: 400 };
    if (id === 'preset.s90c1100') return { enabled: true, preset: 's90c-1100', maxCll: 1100, maxFall: 400 };
    if (id === 'preset.s90c1300') return { enabled: true, preset: 's90c-1300', maxCll: 1300, maxFall: 400 };
    if (id === 'preset.s90c1500') return { enabled: true, preset: 's90c-1500', maxCll: 1500, maxFall: 400 };
    if (id === 'preset.off') return { enabled: false };
    return null;
}

function activePresetId(cfg) {
    cfg = normalize(cfg);
    if (!cfg.enabled) return 'preset.off';
    if (cfg.preset === 's90c-1100') return 'preset.s90c1100';
    if (cfg.preset === 's90c-1300') return 'preset.s90c1300';
    if (cfg.preset === 's90c-1500') return 'preset.s90c1500';
    if (cfg.preset === 'custom') return 'preset.custom';
    return 'preset.s90c1000';
}

module.exports = {
    DEFAULTS: DEFAULTS,
    VALID_PRESETS: VALID_PRESETS,
    VALID_COLOR_SPACES: VALID_COLOR_SPACES,
    VALID_INTERFACE_MODES: VALID_INTERFACE_MODES,
    VALID_DRM_MODES: VALID_DRM_MODES,
    isEarcPort: isEarcPort,
    presetMaxNits: presetMaxNits,
    normalize: normalize,
    presetForId: presetForId,
    activePresetId: activePresetId
};
