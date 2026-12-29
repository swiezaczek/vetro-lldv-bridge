'use strict';

var configLib = require('./config.js');
var helperLib = require('./helper-manager.js');
var diagnostics = require('./diagnostics.js');
var ui = require('./ui.js');

var VERSION = '0.1.0-beta.1';
var MAX_BODY = 16384;

function readJsonBody(req, maxBytes) {
    return new Promise(function (resolve, reject) {
        var chunks = [];
        var total = 0;
        var done = false;
        req.on('data', function (chunk) {
            if (done) return;
            total += chunk.length;
            if (total > maxBytes) {
                done = true;
                reject(new Error('body too large'));
                return;
            }
            chunks.push(chunk);
        });
        req.on('end', function () {
            if (done) return;
            done = true;
            var raw = Buffer.concat(chunks).toString('utf8').replace(/^\s+|\s+$/g, '');
            if (!raw) { resolve({}); return; }
            try { resolve(JSON.parse(raw)); } catch (e) { reject(new Error('invalid JSON')); }
        });
        req.on('error', function (err) {
            if (done) return;
            done = true;
            reject(err);
        });
    });
}

function sendJson(res, code, obj) {
    if (res.writableEnded || res.finished) return;
    var body = JSON.stringify(obj);
    res.writeHead(code, {
        'Content-Type': 'application/json; charset=utf-8',
        'Cache-Control': 'no-store'
    });
    res.end(body);
}

function sendHtml(res, code, html) {
    if (res.writableEnded || res.finished) return;
    res.writeHead(code, {
        'Content-Type': 'text/html; charset=utf-8',
        'Cache-Control': 'no-store'
    });
    res.end(html);
}

module.exports = function (ctx) {
    ctx = ctx || {};
    var logs = [];
    var running = false;
    var lastError = null;
    var lastDiagnosticReport = '';
    var lastStatus = { unitState: 'inactive', audioBridgeState: 'inactive', pid1Mounted: false, helper: null };
    var queue = Promise.resolve();

    function noop() {}
    function serial(fn) {
        var p = queue.then(fn, fn);
        queue = p.then(noop, noop);
        return p;
    }

    function log(msg) {
        var line = new Date().toISOString().slice(11, 19) + ' ' + String(msg);
        logs.push(line);
        if (logs.length > 80) logs.shift();
    }

    function readRawConfig() {
        try {
            if (ctx.config && typeof ctx.config.get === 'function') {
                return ctx.config.get();
            }
        } catch (e) {}
        return {};
    }

    function getConfig() {
        return configLib.normalize(readRawConfig());
    }

    function saveConfig(patch) {
        patch = patch && typeof patch === 'object' ? patch : {};
        var cur = getConfig();
        var merged = {};
        var ck = Object.keys(cur);
        for (var i = 0; i < ck.length; i++) merged[ck[i]] = cur[ck[i]];
        var pk = Object.keys(patch);
        for (var j = 0; j < pk.length; j++) merged[pk[j]] = patch[pk[j]];
        var next = configLib.normalize(merged);
        if (ctx.config && typeof ctx.config.set === 'function') {
            try { ctx.config.set(next); } catch (e) { log('config save error: ' + (e && e.message || e)); }
        }
        return next;
    }

    var helper = helperLib.createHelperManager({
        pluginDir: ctx.dir || __dirname,
        execute: ctx.execute,
        log: log
    });

    function refreshLiveStatus() {
        if (typeof ctx.execute !== 'function') {
            return Promise.resolve(status());
        }
        return helper.readStatus().then(function (st) {
            lastStatus = st;
            return status();
        }, function (err) {
            lastError = String(err && err.message || err);
            return status();
        });
    }

    function syncRuntimeToConfig(cfg) {
        if (typeof ctx.execute !== 'function') {
            return Promise.resolve(status());
        }
        if (!cfg.enabled) {
            return helper.stopAndCleanup().then(function () {
                lastStatus = { unitState: 'inactive', audioBridgeState: lastStatus.audioBridgeState || 'inactive', pid1Mounted: false, helper: null };
                return status();
            });
        }
        return helper.readStatus().then(function (st) {
            lastStatus = st;
            if (st.unitState === 'active' || st.unitState === 'activating') {
                return helper.writeHelperConfig(cfg);
            }
            return helper.startWatcher(cfg);
        }).then(function () {
            return refreshLiveStatus();
        });
    }

    function applyConfigChange(patch) {
        return serial(function () {
            lastError = null;
            var next = saveConfig(patch);
            return syncRuntimeToConfig(next).catch(function (err) {
                lastError = String(err && err.message || err);
                throw err;
            });
        });
    }

    function start() {
        running = true;
        lastError = null;
        var cfg = getConfig();
        if (!cfg.enabled) {
            log('started (disabled — 0 RAM, stock EDID)');
            return Promise.resolve();
        }
        return serial(function () {
            return syncRuntimeToConfig(cfg);
        }).catch(function (err) {
            lastError = String(err && err.message || err);
            log('start error: ' + lastError);
        });
    }

    function stop() {
        running = false;
        return serial(function () {
            if (typeof ctx.execute !== 'function') return Promise.resolve();
            return helper.stopAndCleanup().then(function () {
                lastStatus = { unitState: 'inactive', audioBridgeState: lastStatus.audioBridgeState || 'inactive', pid1Mounted: false, helper: null };
                log('stopped & restored stock EDID');
            }, function (err) {
                lastError = String(err && err.message || err);
                log('stop error: ' + lastError);
            });
        });
    }

    // After a TV restart Vetro starts Shards before its root agent connects, so start() can't run commands yet.
    function onAgent(up) {
        return up && running && getConfig().enabled ? start() : Promise.resolve();
    }

    function status() {
        var cfg = getConfig();
        var h = lastStatus && lastStatus.helper ? lastStatus.helper : {};
        return {
            version: VERSION,
            running: running,
            enabled: cfg.enabled,
            state: h.state || (cfg.enabled ? (lastStatus.unitState || 'starting') : 'disabled'),
            reason: h.reason || (cfg.enabled ? '' : 'off'),
            unitState: lastStatus.unitState || 'inactive',
            audioBridgeState: lastStatus.audioBridgeState || 'inactive',
            mounted: Boolean(h.mounted || lastStatus.pid1Mounted),
            appliedTreeSha256: h.appliedTreeSha256 || '',
            vsvdbHex: h.vsvdbHex || '',
            drmInfoFrameHex: h.drmInfoFrameHex || '',
            targetMaxNits: h.targetMaxNits != null ? h.targetMaxNits : configLib.presetMaxNits(cfg.preset, cfg.customMaxNits),
            targetMinNits: h.targetMinNits != null ? h.targetMinNits : cfg.customMinNits,
            activePort: h.activePort != null ? h.activePort : null,
            pmState: h.pmState != null ? h.pmState : null,
            reloadCount: h.reloadCount != null ? h.reloadCount : 0,
            lastReloadUtc: h.lastReloadUtc || '',
            reloadSpiWarning: Boolean(h.reloadSpiWarning),
            lastHpdStatus: h.lastHpdStatus || 'none',
            stage2ModuleLoaded: Boolean(h.stage2ModuleLoaded),
            stage2State: h.stage2State || (cfg.drmInfoFrameMode === 'off' ? 'off' : 'inactive'),
            stage2Reason: h.stage2Reason || (cfg.drmInfoFrameMode === 'off' ? 'zero-kmod' : ''),
            stage2FirmwareKey: h.stage2FirmwareKey || '',
            config: cfg,
            logs: logs.slice(-20),
            lastError: lastError
        };
    }

    function card() {
        var cfg = getConfig();
        var active = configLib.activePresetId(cfg);
        var note = cfg.enabled
            ? (String(configLib.presetMaxNits(cfg.preset, cfg.customMaxNits)) + ' nit · LLDV')
            : 'Stock EDID';
        return {
            note: note.slice(0, 22),
            choosable: true,
            rows: [
                { id: 'preset.s90c1000', label: 'S90C 1000 nit', value: 'LLDV', ticked: active === 'preset.s90c1000' },
                { id: 'preset.s90c1100', label: 'S90C 1100 nit', value: 'LLDV', ticked: active === 'preset.s90c1100' },
                { id: 'preset.s90c1300', label: 'S90C 1300 nit', value: 'LLDV', ticked: active === 'preset.s90c1300' },
                { id: 'preset.s90c1500', label: 'S90C 1500 nit', value: 'LLDV', ticked: active === 'preset.s90c1500' },
                { id: 'preset.off',      label: 'Off (Stock EDID)', value: '',   ticked: active === 'preset.off' }
            ]
        };
    }

    function cardSelect(rowId) {
        var patch = configLib.presetForId(rowId);
        if (!patch) return Promise.resolve({ ok: false, note: 'Unknown preset' });
        return applyConfigChange(patch).then(function () {
            var nextCard = card();
            return { ok: true, rows: nextCard.rows, note: nextCard.note, choosable: nextCard.choosable };
        }, function (err) {
            return { ok: false, note: String(err && err.message || err).slice(0, 80) };
        });
    }

    function route(req, res, sub) {
        var cleanSub = String(sub || '').replace(/^\/+/, '').split('?')[0];
        var method = String(req && req.method || 'GET').toUpperCase();

        if (method === 'GET' && cleanSub === 'ui') {
            sendHtml(res, 200, ui.renderPage(VERSION));
            return true;
        }
        if (method === 'GET' && cleanSub === 'status') {
            refreshLiveStatus().then(function (st) {
                sendJson(res, 200, st);
            }, function (err) {
                sendJson(res, 500, { error: String(err && err.message || err) });
            });
            return true;
        }
        if (method === 'POST' && cleanSub === 'config') {
            readJsonBody(req, MAX_BODY).then(function (body) {
                return applyConfigChange(body);
            }).then(function (st) {
                sendJson(res, 200, st);
            }, function (err) {
                sendJson(res, 400, { error: String(err && err.message || err) });
            });
            return true;
        }
        if (method === 'POST' && cleanSub === 'hpd') {
            readJsonBody(req, MAX_BODY).then(function (body) {
                var port = parseInt(body && body.port, 10);
                var cfg = getConfig();
                if (isNaN(port) || port < 1 || port > 4) {
                    sendJson(res, 400, { ok: false, status: 'InvalidPort', error: 'invalid-port' });
                    return;
                }
                // Hard Layer 1 API guard: NEVER allow HPD on HDMI 3 / eARC!
                if (configLib.isEarcPort(port, cfg)) {
                    sendJson(res, 400, { ok: false, status: 'BlockedEarc', port: port, error: 'hpd-blocked-earc' });
                    return;
                }
                return serial(function () {
                    return helper.triggerManualHpd(port, cfg);
                }).then(function (r) {
                    sendJson(res, r && r.ok ? 200 : 400, r);
                });
            }).catch(function (err) {
                sendJson(res, 400, { error: String(err && err.message || err) });
            });
            return true;
        }
        if (method === 'POST' && cleanSub === 'verify') {
            serial(function () {
                return helper.verifyEdid(getConfig());
            }).then(function (r) {
                sendJson(res, 200, r);
            }, function (err) {
                sendJson(res, 500, { error: String(err && err.message || err) });
            });
            return true;
        }
        if (method === 'POST' && cleanSub === 'stage2/preflight') {
            serial(function () {
                return helper.stage2Preflight();
            }).then(function (r) {
                sendJson(res, 200, r);
            }, function (err) {
                sendJson(res, 500, { error: String(err && err.message || err) });
            });
            return true;
        }
        if (method === 'POST' && cleanSub === 'encode-vsvdb') {
            readJsonBody(req, MAX_BODY).then(function (body) {
                return serial(function () {
                    return helper.encodeVsvdb(body || getConfig());
                });
            }).then(function (r) {
                sendJson(res, 200, r);
            }, function (err) {
                sendJson(res, 400, { error: String(err && err.message || err) });
            });
            return true;
        }
        if (method === 'POST' && cleanSub === 'restore') {
            serial(function () {
                saveConfig({ enabled: false });
                return helper.stopAndCleanup().then(function (r) {
                    lastStatus = { unitState: 'inactive', audioBridgeState: lastStatus.audioBridgeState || 'inactive', pid1Mounted: false, helper: null };
                    return r;
                });
            }).then(function (r) {
                sendJson(res, 200, r);
            }, function (err) {
                sendJson(res, 500, { error: String(err && err.message || err) });
            });
            return true;
        }
        if (method === 'POST' && cleanSub === 'diagnostics/report') {
            serial(function () {
                if (typeof ctx.execute !== 'function') {
                    throw new Error('exec permission unavailable');
                }
                return ctx.execute(diagnostics.buildDiagnosticsProbeCommand(), 10000).then(function (r) {
                    var st = status();
                    var report = diagnostics.formatReport({
                        version: VERSION,
                        timestamp: new Date().toISOString(),
                        state: st.state,
                        preset: st.config.preset,
                        vsvdbHex: st.vsvdbHex,
                        drmInfoFrameHex: st.drmInfoFrameHex,
                        reloadCount: st.reloadCount,
                        stage2State: st.stage2State,
                        stage2Reason: st.stage2Reason,
                        stage2ModuleLoaded: st.stage2ModuleLoaded,
                        stage2FirmwareKey: st.stage2FirmwareKey,
                        probeOutput: String(r && r.stdout || '')
                    });
                    lastDiagnosticReport = report;
                    return { ok: true, report: report, bytes: Buffer.byteLength(report, 'utf8'), filename: 'lldv-bridge-diagnostics.txt' };
                });
            }).then(function (r) {
                sendJson(res, 200, r);
            }, function (err) {
                sendJson(res, 500, { error: String(err && err.message || err) });
            });
            return true;
        }
        if (method === 'GET' && cleanSub === 'diagnostics/report.txt') {
            if (!lastDiagnosticReport) {
                sendJson(res, 404, { error: 'No diagnostic report generated yet' });
                return true;
            }
            if (!res.writableEnded && !res.finished) {
                res.writeHead(200, {
                    'Content-Type': 'text/plain; charset=utf-8',
                    'Content-Disposition': 'attachment; filename="lldv-bridge-diagnostics.txt"',
                    'Cache-Control': 'no-store'
                });
                res.end(lastDiagnosticReport);
            }
            return true;
        }
        return false;
    }

    return {
        start: start,
        stop: stop,
        onAgent: onAgent,
        status: status,
        route: route,
        card: card,
        cardSelect: cardSelect
    };
};
