'use strict';

var assert = require('assert');
var fs = require('fs');
var path = require('path');
var vm = require('vm');
var EventEmitter = require('events');

var configLib = require('./config.js');
var helperLib = require('./helper-manager.js');
var diagnostics = require('./diagnostics.js');
var ui = require('./ui.js');
var createPlugin = require('./index.js');
var pack = require('./pack.cjs');

var passed = 0;
var failed = 0;

function runTest(name, fn) {
    try {
        var r = fn();
        if (r && typeof r.then === 'function') {
            return r.then(function () {
                passed++;
                console.log('[PASS] ' + name);
            }, function (err) {
                failed++;
                console.error('[FAIL] ' + name + ': ' + (err && err.stack || err));
            });
        }
        passed++;
        console.log('[PASS] ' + name);
        return Promise.resolve();
    } catch (err) {
        failed++;
        console.error('[FAIL] ' + name + ': ' + (err && err.stack || err));
        return Promise.resolve();
    }
}

function makeMockReq(method, bodyObj) {
    var req = new EventEmitter();
    req.method = method;
    process.nextTick(function () {
        if (bodyObj !== undefined) {
            req.emit('data', Buffer.from(JSON.stringify(bodyObj), 'utf8'));
        }
        req.emit('end');
    });
    return req;
}

function makeMockRes() {
    return new Promise(function (resolve) {
        var res = {
            statusCode: 0,
            headers: {},
            body: '',
            writableEnded: false,
            finished: false,
            writeHead: function (code, headers) {
                res.statusCode = code;
                res.headers = headers || {};
            },
            end: function (chunk) {
                if (chunk) res.body += String(chunk);
                res.writableEnded = true;
                res.finished = true;
                resolve(res);
            }
        };
        res._ready = null;
        resolve.res = res;
    });
}

function invokeRoute(plugin, method, sub, bodyObj) {
    return new Promise(function (resolve, reject) {
        var req = makeMockReq(method, bodyObj);
        var res = {
            statusCode: 0,
            headers: {},
            body: '',
            writableEnded: false,
            finished: false,
            writeHead: function (code, headers) {
                res.statusCode = code;
                res.headers = headers || {};
            },
            end: function (chunk) {
                if (chunk) res.body += String(chunk);
                res.writableEnded = true;
                res.finished = true;
                resolve(res);
            }
        };
        var handled = plugin.route(req, res, sub);
        if (!handled) reject(new Error('Route not handled: ' + method + ' ' + sub));
    });
}

var chain = Promise.resolve();

chain = chain.then(function () {
    return runTest('All shard JS files parse cleanly as Node/ES5 via vm.Script', function () {
        var files = ['index.js', 'config.js', 'helper-manager.js', 'diagnostics.js', 'ui.js'];
        for (var i = 0; i < files.length; i++) {
            var src = fs.readFileSync(path.join(__dirname, files[i]), 'utf8');
            new vm.Script(src, { filename: files[i] });
            // Verify no ES6 arrow functions or let/const in shard runtime JS (Node 4.4.3 safe)
            assert.strictEqual(/\b(const|let)\s+/.test(src), false, files[i] + ' must stay strict ES5');
            assert.strictEqual(/=>/.test(src), false, files[i] + ' must not use arrow functions');
        }
    });
});

chain = chain.then(function () {
    return runTest('config.js enforces user defaults, bounds, and hard HDMI 3 eARC exclusion', function () {
        var d = configLib.normalize({});
        assert.strictEqual(d.enabled, false);
        assert.strictEqual(d.preset, 's90c-1000');
        assert.strictEqual(d.customMaxNits, 1000);
        assert.strictEqual(d.customMinNits, 0.005);
        assert.strictEqual(d.colorSpace, 'dci-p3');
        assert.strictEqual(d.interfaceMode, 'lldv-only');
        assert.strictEqual(d.promote20ExtFlag, false, 'promote20ExtFlag defaults to false');
        assert.strictEqual(d.autoHpd, true, 'autoHpd defaults to true');
        assert.strictEqual(d.hpdDelayMs, 1500);
        assert.deepStrictEqual(d.targetPorts, [1, 2, 4]);
        assert.strictEqual(d.earcPort, 3);
        assert.strictEqual(d.drmInfoFrameMode, 'off');
        assert.strictEqual(d.drmLatchMs, 1000);

        // Attempting to add HDMI 3 into targetPorts is stripped
        var stripped = configLib.normalize({ targetPorts: [1, 2, 3, 4, 99], customMaxNits: 99999, customMinNits: -5, hpdDelayMs: 50, drmLatchMs: 99999, drmInfoFrameMode: 'invalid' });
        assert.deepStrictEqual(stripped.targetPorts, [1, 2, 4]);
        assert.strictEqual(stripped.customMaxNits, 4000);
        assert.strictEqual(stripped.customMinNits, 0);
        assert.strictEqual(stripped.hpdDelayMs, 500);
        assert.strictEqual(stripped.drmLatchMs, 5000);
        assert.strictEqual(stripped.drmInfoFrameMode, 'off');
        assert.strictEqual(configLib.isEarcPort(3, stripped), true);
        assert.strictEqual(configLib.isEarcPort(1, stripped), false);
    });
});

chain = chain.then(function () {
    return runTest('helper-manager.js ExecStopPost is UEP-safe (signed /bin/sh -c, zero backslashes, clean sentinel + umount fallback)', function () {
        var cmd = helperLib.buildExecStopPostCommand();
        assert.strictEqual(cmd.indexOf('/bin/sh -c "'), 0);
        assert.strictEqual(cmd.indexOf('\\'), -1, 'must contain ZERO backslashes for SamsungTvRootAgent safety');
        assert.ok(cmd.indexOf('/tmp/vldv.ok') > 0, 'guards against clean-stop sentinel');
        assert.ok(cmd.indexOf('--restore-only') > 0, 'runs helper --restore-only first');
        assert.ok(cmd.indexOf('nsenter -t 1 -m -- umount /lib/firmware/hdmiedid') > 0, 'shell fallback unmounts /lib/firmware/hdmiedid');
        assert.ok(cmd.indexOf('rmmod vldv_pq vldv_drm') > 0, 'shell fallback unloads both Stage 2 modules');
    });
});

chain = chain.then(function () {
    return runTest('ui.js renders CSP-safe HTML with HDMI 3 eARC permanently disabled', function () {
        var html = ui.renderPage('0.1.0-beta.1');
        assert.ok(html.indexOf('<!DOCTYPE html>') === 0);
        assert.strictEqual(/\bonclick\s*=/.test(html), false, 'no inline onclick handlers');
        assert.strictEqual(/\beval\s*\(/.test(html), false, 'no eval');
        assert.ok(html.indexOf('id="p3" disabled') > 0, 'HDMI 3 port checkbox disabled');
        assert.ok(html.indexOf('id="btnHpd3" disabled') > 0, 'HDMI 3 HPD button disabled');
        assert.ok(html.indexOf('warnMode20') > 0, 'includes HDMI 2.0 warning banner');
        assert.ok(html.indexOf('warnSpi') > 0, 'includes MICOM SPI wear warning banner');
        assert.ok(html.indexOf('id="stStage2"') > 0, 'includes Stage 2 status chip');
        assert.ok(html.indexOf('id="btnPreflight"') > 0, 'includes Stage 2 read-only preflight button');
        assert.ok(html.indexOf('id="cfgMaxCll"') > 0 && html.indexOf('id="cfgLatchMs"') > 0, 'includes Stage 2 MaxCLL & Latch controls');
        assert.ok(html.indexOf('$("cfgMaxCll").value = 1500') > 0, 'preset buttons sync cfgMaxCll with selected luminance');
        var diagText = diagnostics.formatReport({ version: '0.1.0-beta.1', state: 'active', preset: 's90c-1300', stage2State: 'active', stage2Reason: 'auto-lldv', stage2ModuleLoaded: true, stage2FirmwareKey: '13432690:abc' });
        assert.ok(diagText.indexOf('stage2State: active (auto-lldv)') >= 0 && diagText.indexOf('stage2ModuleLoaded: true') >= 0, 'diagnostics includes Stage 2 state');
    });
});

chain = chain.then(function () {
    return runTest('HTTP API & lifecycle: POST hpd blocks HDMI 3 eARC with 0 exec calls; enable/change/disable lifecycle clean', function () {
        var storedCfg = {};
        var execCalls = [];
        var unitActive = false;

        var plugin = createPlugin({
            dir: __dirname,
            config: {
                get: function () { return storedCfg; },
                set: function (v) { storedCfg = v; }
            },
            execute: function (cmd) {
                execCalls.push(cmd);
                if (cmd.indexOf('systemctl is-active vetro-lldv-bridge') >= 0 && cmd.indexOf('PID1_MNT=') >= 0) {
                    return Promise.resolve({
                        exit_code: 0,
                        stdout: 'UNIT=' + (unitActive ? 'active' : 'inactive') + '\nAUDIO=active\nPID1_MNT=' + (unitActive ? '1' : '0') + '\n{"state":"' + (unitActive ? 'active' : 'disabled') + '","mounted":' + (unitActive ? 'true' : 'false') + ',"reloadCount":1}\n'
                    });
                }
                if (cmd.indexOf('systemd-run') >= 0) {
                    unitActive = true;
                    return Promise.resolve({ exit_code: 0, stdout: 'Running as unit: vetro-lldv-bridge.service\n' });
                }
                if (cmd.indexOf('UNIT_STOPPED=') >= 0) {
                    unitActive = false;
                    return Promise.resolve({ exit_code: 0, stdout: 'UNIT_STOPPED=inactive LOAD_STATE=not-found CLEAN_STOP=1\n' });
                }
                if (cmd.indexOf('--hpd 1') >= 0) {
                    return Promise.resolve({ exit_code: 0, stdout: '{"ok":true,"status":"Ok","port":1,"errno":22,"detail":"hpd-pulsed"}\n' });
                }
                if (cmd.indexOf('--stage2-preflight') >= 0) {
                    return Promise.resolve({ exit_code: 0, stdout: '{"ok":true,"reason":"ready","firmwareKey":"13432690:9201f6110c34"}\n' });
                }
                return Promise.resolve({ exit_code: 0, stdout: 'OK\n' });
            }
        });

        return invokeRoute(plugin, 'POST', 'hpd', { port: 3 }).then(function (rEarc) {
            assert.strictEqual(rEarc.statusCode, 400, 'HTTP 400 for HDMI 3 eARC HPD');
            var body = JSON.parse(rEarc.body);
            assert.strictEqual(body.error, 'hpd-blocked-earc');
            assert.strictEqual(execCalls.length, 0, 'ZERO ctx.execute calls on blocked HDMI 3 eARC!');

            return invokeRoute(plugin, 'POST', 'hpd', { port: 1 });
        }).then(function (rHpd1) {
            assert.strictEqual(rHpd1.statusCode, 200, 'HTTP 200 for HDMI 1 HPD');
            assert.strictEqual(JSON.parse(rHpd1.body).ok, true);

            return invokeRoute(plugin, 'POST', 'config', { enabled: true, preset: 's90c-1300' });
        }).then(function (rCfg) {
            assert.strictEqual(rCfg.statusCode, 200);
            var st = JSON.parse(rCfg.body);
            assert.strictEqual(st.enabled, true);
            assert.strictEqual(st.config.preset, 's90c-1300');
            assert.strictEqual(st.mounted, true);

            // Control Center card reflects active preset
            var card = plugin.card();
            assert.strictEqual(card.choosable, true);
            var activeRow = card.rows.filter(function (x) { return x.ticked; })[0];
            assert.strictEqual(activeRow.id, 'preset.s90c1300');

            return invokeRoute(plugin, 'POST', 'stage2/preflight', {});
        }).then(function (rPre) {
            assert.strictEqual(rPre.statusCode, 200);
            var pre = JSON.parse(rPre.body);
            assert.strictEqual(pre.ok, true);
            assert.strictEqual(pre.reason, 'ready');

            // Restore disables & stops unit cleanly
            return invokeRoute(plugin, 'POST', 'restore', {});
        }).then(function (rRest) {
            assert.strictEqual(rRest.statusCode, 200);
            assert.strictEqual(storedCfg.enabled, false);
            assert.strictEqual(unitActive, false);
        });
    });
});

chain = chain.then(function () {
    return runTest('TV restart: watcher starts once the root agent connects, not when disabled', function () {
        function boot(enabled) {
            var agentUp = false;
            var starts = 0;
            var plugin = createPlugin({
                dir: __dirname,
                config: { get: function () { return { enabled: enabled }; }, set: function () {} },
                execute: function (cmd) {
                    if (!agentUp) return Promise.reject(new Error('agent not connected'));
                    if (cmd.indexOf('systemd-run') >= 0) starts++;
                    return Promise.resolve({ exit_code: 0, stdout: 'UNIT=inactive\n' });
                }
            });
            return plugin.start().then(function () {
                assert.strictEqual(starts, 0);
                return plugin.onAgent(false);
            }).then(function () {
                agentUp = true;
                return plugin.onAgent(true);
            }).then(function () {
                assert.strictEqual(plugin.status().lastError, null);
                return starts;
            });
        }
        return boot(true).then(function (n) {
            assert.strictEqual(n, 1);
            return boot(false);
        }).then(function (n) {
            assert.strictEqual(n, 0);
        });
    });
});

chain = chain.then(function () {
    return runTest('pack.cjs builds valid .vplugin passing Vetro plugin-host.js checkBundle() well under 528 KB', function () {
        var res = pack.buildBundle(__dirname, { skipBuild: true });
        assert.ok(fs.existsSync(res.outFile), 'dist .vplugin created');
        assert.ok(res.fileCount <= 20, 'file count <= 20 (' + res.fileCount + ')');
        assert.ok(res.filesBytes < 524288, 'payload < 524288 (' + res.filesBytes + ')');
        assert.ok(res.bundleBytes < 528384, 'bundle < 528384 (' + res.bundleBytes + ')');
        assert.ok(res.bundleBytes < 150000, 'Stage 1 bundle stays lean (< 150 KB, actual ' + res.bundleBytes + ' B)');
        assert.strictEqual(res.sha256.length, 64);
    });
});

chain.then(function () {
    console.log('NODE TESTS DONE: passed=' + passed + ' failed=' + failed);
    if (failed > 0) process.exit(1);
});
