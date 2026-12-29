'use strict';

var fs = require('fs');
var path = require('path');
var configLib = require('./config.js');

var WORK_DIR = '/tmp/vetro-lldv-bridge';
var DLL_PATH = WORK_DIR + '/lldv-bridge.dll';
var RUNTIME_CFG_PATH = WORK_DIR + '/lldv-bridge.runtimeconfig.json';
var HELPER_CFG_PATH = WORK_DIR + '/config.json';
var STATUS_PATH = WORK_DIR + '/status.json';
var PARENT_PID_PATH = WORK_DIR + '/parent.pid';
var CLEAN_SENTINEL_PATH = '/tmp/vldv.ok';
var UNIT_NAME = 'vetro-lldv-bridge';
var DOTNET_BIN = '/usr/bin/dotnet';
var DEFAULT_PARENT_GRACE_SEC = 45;

function toBuf(str, enc) {
    if (typeof Buffer.from === 'function') {
        try { return Buffer.from(str, enc); } catch (e) {}
    }
    return new Buffer(str, enc);
}

var RUNTIME_CONFIG_JSON = '{\n' +
    '  "runtimeOptions": {\n' +
    '    "tfm": "netcoreapp3.1",\n' +
    '    "rollForward": "Major",\n' +
    '    "framework": {\n' +
    '      "name": "Microsoft.NETCore.App",\n' +
    '      "version": "3.1.0"\n' +
    '    },\n' +
    '    "configProperties": {\n' +
    '      "System.Globalization.Invariant": true,\n' +
    '      "System.GC.Concurrent": false,\n' +
    '      "System.GC.ConserveMemory": 9,\n' +
    '      "System.Runtime.TieredCompilation": false,\n' +
    '      "System.Reflection.Metadata.MetadataUpdater.IsSupported": false,\n' +
    '      "System.Resources.UseSystemResourceKeys": true\n' +
    '    }\n' +
    '  }\n' +
    '}\n';

// Backslash-free POSIX single-quoting (safe under SamsungTvRootAgent which doubles backslashes)
function shellQuote(s) {
    return "'" + String(s || '').replace(/'/g, "'\"'\"'") + "'";
}

function readParentStartTicks(pid) {
    try {
        var stat = fs.readFileSync('/proc/' + pid + '/stat', 'utf8');
        var rp = stat.lastIndexOf(')');
        if (rp < 0) return -1;
        var fields = stat.slice(rp + 2).replace(/^\s+/, '').split(/\s+/);
        if (fields.length > 19) {
            var v = parseInt(fields[19], 10);
            if (!isNaN(v) && v > 0) return v;
        }
    } catch (e) {}
    return -1;
}

function parseJsonLine(stdout) {
    var lines = String(stdout || '').split(/\r?\n/);
    for (var i = lines.length - 1; i >= 0; i--) {
        var line = lines[i].replace(/^\s+|\s+$/g, '');
        if (line.charAt(0) === '{' && line.charAt(line.length - 1) === '}') {
            try { return JSON.parse(line); } catch (e) {}
        }
    }
    return null;
}

// Quote-free & backslash-free POSIX command safe inside systemd ExecStopPost=/bin/sh -c "..."
// Runs ONLY when watcher did not exit cleanly (sentinel /tmp/vldv.ok absent):
// first tries lldv-bridge.dll --restore-only (which takes /tmp/vetro-hdmi-edid.lock and reloads stock EDID),
// and falls back to pure-shell nsenter umount + rmmod vldv_pq vldv_drm + tmpfs staging cleanup.
function buildExecStopPostCommand() {
    return '/bin/sh -c "[ -f ' + CLEAN_SENTINEL_PATH + ' ]||{ d=' + DLL_PATH + ';[ -f $d ]&&' +
        DOTNET_BIN + ' $d --restore-only||{ nsenter -t 1 -m -- umount /lib/firmware/hdmiedid 2>/dev/null;rmmod vldv_pq vldv_drm 2>/dev/null;rm -rf ' +
        WORK_DIR + '/hdmiedid;};};true"';
}

function buildStopUnitCommand() {
    var unit = UNIT_NAME + '.service';
    return 'u=' + unit + '; ' +
        'q(){ st=inactive; ls=not-found; for kv in $(systemctl show -p ActiveState -p LoadState $u 2>/dev/null); do ' +
        'case "$kv" in ActiveState=*) st=${kv#ActiveState=} ;; LoadState=*) ls=${kv#LoadState=} ;; esac; done; ' +
        '[ -n "$st" ] || st=inactive; }; ' +
        'q; ' +
        'if [ "$st" != "inactive" ] || [ "$ls" != "not-found" ]; then ' +
        'systemctl reset-failed $u >/dev/null 2>&1 || true; ' +
        'case "$st" in active*|activating*|reloading*) systemctl stop --no-block $u >/dev/null 2>&1 || true ;; esac; ' +
        'i=0; gc=0; while [ $i -lt 30 ]; do ' +
        'q; ' +
        'case "$st" in ' +
        'failed*) gc=0; systemctl reset-failed $u >/dev/null 2>&1 || true ;; ' +
        'inactive*|unknown*) ' +
        'case "$ls" in not-found|\'\') break ;; esac; ' +
        'systemctl reset-failed $u >/dev/null 2>&1 || true; ' +
        'gc=$((gc+1)); [ $gc -ge 3 ] && break ;; ' +
        '*) gc=0 ;; ' +
        'esac; ' +
        '(sleep 0.2 2>/dev/null || sleep 1); i=$((i+1)); done; ' +
        'case "$st:$ls" in inactive:not-found|inactive:|unknown:not-found|unknown:) ;; ' +
        '*) systemctl reset-failed $u >/dev/null 2>&1 || true; q ;; esac; ' +
        'fi; ' +
        'cs=0; case "$st" in inactive*|failed*|unknown*) if [ -f ' + CLEAN_SENTINEL_PATH + ' ]; then cs=1; rm -f ' + CLEAN_SENTINEL_PATH + '; fi ;; esac; ' +
        'echo "UNIT_STOPPED=$st LOAD_STATE=$ls CLEAN_STOP=$cs"';
}

function buildStopCleanupCommand() {
    return 'st=$(systemctl is-active ' + UNIT_NAME + '.service 2>/dev/null); ' +
        'case "$st" in active*|activating*|deactivating*) ;; *) rm -rf ' + WORK_DIR + ' ' + CLEAN_SENTINEL_PATH + ' ;; esac; ' +
        'mnt=$(grep -c "/hdmiedid " /proc/1/mountinfo 2>/dev/null || echo 0); echo "PID1_MNT=$mnt"';
}

function isUnitStopped(unitState) {
    return !unitState || unitState.indexOf('inactive') === 0 || unitState.indexOf('unknown') === 0;
}

function parseStoppedUnitState(out) {
    var m = /UNIT_STOPPED=([^\s\r\n]+)/.exec(String(out || ''));
    return m ? m[1] : '';
}

function createHelperManager(opts) {
    opts = opts || {};
    var pluginDir = opts.pluginDir || __dirname;
    var execFn = opts.execute;
    var log = typeof opts.log === 'function' ? opts.log : function () {};

    function ensureExec() {
        if (typeof execFn !== 'function') {
            return Promise.reject(new Error('exec permission unavailable'));
        }
        return Promise.resolve();
    }

    function execChecked(cmd, timeoutMs, label) {
        return ensureExec().then(function () {
            return execFn(cmd, timeoutMs);
        }).then(function (r) {
            if (r && r.timed_out) {
                throw new Error((label || 'exec') + ' timed out');
            }
            if (r && typeof r.exit_code === 'number' && r.exit_code !== 0) {
                var detail = String(r.stderr || r.stdout || '').replace(/\s+/g, ' ').trim();
                throw new Error((label || 'exec') + ' failed (rc=' + r.exit_code + ')' + (detail ? ': ' + detail.slice(0, 160) : ''));
            }
            return r;
        });
    }

    function extractBinary() {
        return ensureExec().then(function () {
            var b64Path = path.join(pluginDir, 'lldv-bridge.dll.gz.b64');
            if (!fs.existsSync(b64Path)) {
                throw new Error('Missing helper asset: ' + b64Path);
            }
            var rtB64 = toBuf(RUNTIME_CONFIG_JSON, 'utf8').toString('base64');
            var cmd = 'set -e; mkdir -p ' + WORK_DIR + '; chmod 0755 ' + WORK_DIR + '; ' +
                'chsmack -a "_" ' + WORK_DIR + ' >/dev/null 2>&1 || true; ' +
                'printf %s ' + shellQuote(rtB64) + ' | base64 -d > ' + RUNTIME_CFG_PATH + '.tmp; ' +
                'chsmack -a "_" ' + RUNTIME_CFG_PATH + '.tmp >/dev/null 2>&1 || true; ' +
                'mv -f ' + RUNTIME_CFG_PATH + '.tmp ' + RUNTIME_CFG_PATH + '; ' +
                'base64 -d < ' + shellQuote(b64Path) + ' | gzip -dc > ' + DLL_PATH + '.tmp; ' +
                'chmod 0644 ' + DLL_PATH + '.tmp; ' +
                'chsmack -a "_" ' + DLL_PATH + '.tmp >/dev/null 2>&1 || true; ' +
                'mv -f ' + DLL_PATH + '.tmp ' + DLL_PATH + '; ' +
                'echo "EXTRACTED_BYTES=$(wc -c < ' + DLL_PATH + ')"';
            return execChecked(cmd, 15000, 'extractBinary').then(function (r) {
                log('helper extracted: ' + String((r && r.stdout) || '').replace(/\s+/g, ' ').trim());
                return true;
            });
        });
    }

    function writeHelperConfig(cfg) {
        var norm = configLib.normalize(cfg);
        var json = JSON.stringify(norm);
        var b64 = toBuf(json, 'utf8').toString('base64');
        var ppid = process.pid;
        var pstart = readParentStartTicks(ppid);
        var pstartInit = pstart > 0
            ? ('ps=' + String(pstart) + '; ')
            : ('ps=$(awk -F") " \'{split($2,a);print a[20]}\' /proc/' + ppid + '/stat 2>/dev/null); ps=${ps:--1}; ');
        var cmd = 'set -e; mkdir -p ' + WORK_DIR + '; chmod 0755 ' + WORK_DIR + '; ' +
            'chsmack -a "_" ' + WORK_DIR + ' >/dev/null 2>&1 || true; ' +
            pstartInit +
            'printf "%s %s" ' + String(ppid) + ' "$ps" > ' + PARENT_PID_PATH + '; ' +
            'printf %s ' + shellQuote(b64) + ' | base64 -d > ' + HELPER_CFG_PATH + '.tmp; ' +
            'chmod 0644 ' + HELPER_CFG_PATH + '.tmp; ' +
            'chsmack -a "_" ' + HELPER_CFG_PATH + '.tmp >/dev/null 2>&1 || true; ' +
            'mv -f ' + HELPER_CFG_PATH + '.tmp ' + HELPER_CFG_PATH;
        return execChecked(cmd, 5000, 'writeHelperConfig');
    }

    function stopUnitOnly() {
        return execChecked(buildStopUnitCommand(), 7500, 'stopUnitOnly').then(function (r) {
            var out = String((r && r.stdout) || '');
            r.cleanStopped = /CLEAN_STOP=1/.test(out);
            r.unitState = parseStoppedUnitState(out);
            return r;
        });
    }

    function startWatcher(cfg, startOpts) {
        startOpts = startOpts || {};
        var graceSec = Math.max(DEFAULT_PARENT_GRACE_SEC, parseInt(startOpts.parentGraceSec, 10) || DEFAULT_PARENT_GRACE_SEC);
        return extractBinary().then(function () {
            return writeHelperConfig(cfg);
        }).then(function () {
            return stopUnitOnly().catch(function () { return { unitState: 'timeout' }; });
        }).then(function (stopRes) {
            if (stopRes && !isUnitStopped(stopRes.unitState)) {
                return stopUnitOnly();
            }
            return stopRes;
        }).then(function () {
            var ppid = process.pid;
            var pstart = readParentStartTicks(ppid);
            var stopPostCmd = buildExecStopPostCommand();
            var args = [
                'systemd-run',
                '--unit=' + UNIT_NAME,
                '-p', 'TimeoutStopSec=8s',
                '-p', 'Environment=DOTNET_EnableDiagnostics=0 COMPlus_EnableDiagnostics=0',
                '-p', 'StandardOutput=null',
                '-p', 'StandardError=null',
                '-p', 'ExecStopPost=' + stopPostCmd,
                DOTNET_BIN, DLL_PATH,
                '--watch',
                '--parent-pid', String(ppid),
                '--parent-start', String(pstart)
            ];
            if (graceSec !== DEFAULT_PARENT_GRACE_SEC) {
                args.push('--parent-grace-sec', String(graceSec));
            }
            var parts = [];
            for (var i = 0; i < args.length; i++) {
                var a = String(args[i]);
                parts.push(/^[A-Za-z0-9_./:=+-]+$/.test(a) ? a : shellQuote(a));
            }
            var cmd = 'rm -f ' + STATUS_PATH + ' ' + CLEAN_SENTINEL_PATH + '; ' + parts.join(' ');
            return execChecked(cmd, 12000, 'startWatcher').catch(function (err) {
                var msg = String(err && err.message || err);
                if (!/already exists|unitexists|file exists/i.test(msg)) throw err;
                return stopUnitOnly().then(function () {
                    return execChecked(cmd, 12000, 'startWatcher');
                });
            }).then(function (r) {
                log('watcher started: ' + UNIT_NAME);
                return r;
            });
        });
    }

    function readStatus() {
        return ensureExec().then(function () {
            var cmd = 'u=$(systemctl is-active ' + UNIT_NAME + '.service 2>/dev/null); echo "UNIT=${u:-inactive}"; ' +
                'a=$(systemctl is-active vetro-audio-bridge.service 2>/dev/null); echo "AUDIO=${a:-inactive}"; ' +
                'm=$(grep -c "/hdmiedid " /proc/1/mountinfo 2>/dev/null || echo 0); echo "PID1_MNT=$m"; ' +
                'if [ -f ' + STATUS_PATH + ' ]; then cat ' + STATUS_PATH + '; fi';
            return execFn(cmd, 4000).then(function (r) {
                var out = String((r && r.stdout) || '');
                var mUnit = /UNIT=([^\r\n]+)/.exec(out);
                var mAudio = /AUDIO=([^\r\n]+)/.exec(out);
                var mMnt = /PID1_MNT=(\d+)/.exec(out);
                return {
                    unitState: mUnit ? mUnit[1].replace(/^\s+|\s+$/g, '') : 'unknown',
                    audioBridgeState: mAudio ? mAudio[1].replace(/^\s+|\s+$/g, '') : 'inactive',
                    pid1Mounted: mMnt ? (parseInt(mMnt[1], 10) > 0) : false,
                    helper: parseJsonLine(out)
                };
            });
        });
    }

    function triggerManualHpd(port, cfg) {
        var p = parseInt(port, 10);
        if (isNaN(p) || p < 1 || p > 4) {
            return Promise.resolve({ ok: false, status: 'InvalidPort', port: port, error: 'invalid-port' });
        }
        // Layer 1 JS guard: NEVER allow HPD on HDMI 3 / eARC
        if (configLib.isEarcPort(p, cfg)) {
            return Promise.resolve({ ok: false, status: 'BlockedEarc', port: p, error: 'hpd-blocked-earc' });
        }
        return ensureExec().then(function () {
            var runCmd = 'DOTNET_EnableDiagnostics=0 COMPlus_EnableDiagnostics=0 ' + DOTNET_BIN + ' ' + DLL_PATH + ' --hpd ' + String(p);
            var cmd = 'if [ -f ' + DLL_PATH + ' ]; then ' + runCmd + '; else echo \'{"ok":false,"status":"NotStaged","error":"helper-not-staged"}\'; fi';
            return execFn(cmd, 12000).then(function (r) {
                var parsed = parseJsonLine(r && r.stdout);
                if (parsed && parsed.error === 'helper-not-staged') {
                    return extractBinary().then(function () {
                        return writeHelperConfig(cfg || {});
                    }).then(function () {
                        return execFn(runCmd, 12000);
                    }).then(function (r2) {
                        return parseJsonLine(r2 && r2.stdout) || { ok: false, error: 'unparseable-hpd-reply' };
                    });
                }
                return parsed || { ok: false, error: 'unparseable-hpd-reply' };
            });
        });
    }

    function verifyEdid(cfg) {
        return ensureExec().then(function () {
            var runCmd = 'DOTNET_EnableDiagnostics=0 COMPlus_EnableDiagnostics=0 ' + DOTNET_BIN + ' ' + DLL_PATH + ' --verify';
            var cmd = 'if [ -f ' + DLL_PATH + ' ]; then ' + runCmd + '; else echo \'{"ok":false,"error":"helper-not-staged"}\'; fi';
            return execFn(cmd, 12000).then(function (r) {
                var parsed = parseJsonLine(r && r.stdout);
                if (parsed && parsed.error === 'helper-not-staged') {
                    return extractBinary().then(function () {
                        return writeHelperConfig(cfg || {});
                    }).then(function () {
                        return execFn(runCmd, 12000);
                    }).then(function (r2) {
                        return parseJsonLine(r2 && r2.stdout) || { ok: false, error: 'unparseable-verify-reply' };
                    });
                }
                return parsed || { ok: false, error: 'unparseable-verify-reply' };
            });
        });
    }

    function stage2Preflight() {
        return ensureExec().then(function () {
            var runCmd = 'DOTNET_EnableDiagnostics=0 COMPlus_EnableDiagnostics=0 ' + DOTNET_BIN + ' ' + DLL_PATH + ' --stage2-preflight';
            var cmd = 'if [ -f ' + DLL_PATH + ' ]; then ' + runCmd + '; else echo \'{"ok":false,"error":"helper-not-staged"}\'; fi';
            return execFn(cmd, 12000).then(function (r) {
                var parsed = parseJsonLine(r && r.stdout);
                if (parsed && parsed.error === 'helper-not-staged') {
                    return extractBinary().then(function () {
                        return execFn(runCmd, 12000);
                    }).then(function (r2) {
                        return parseJsonLine(r2 && r2.stdout) || { ok: false, error: 'unparseable-preflight-reply' };
                    });
                }
                return parsed || { ok: false, error: 'unparseable-preflight-reply' };
            });
        });
    }

    function encodeVsvdb(cfg) {
        return ensureExec().then(function () {
            var norm = configLib.normalize(cfg || {});
            var runCmd = 'DOTNET_EnableDiagnostics=0 COMPlus_EnableDiagnostics=0 ' + DOTNET_BIN + ' ' + DLL_PATH +
                ' --encode-vsvdb --preset ' + shellQuote(norm.preset) +
                ' --max-nits ' + String(norm.customMaxNits) +
                ' --min-nits ' + String(norm.customMinNits) +
                ' --colorspace ' + shellQuote(norm.colorSpace);
            var cmd = 'if [ -f ' + DLL_PATH + ' ]; then ' + runCmd + '; else echo \'{"ok":false,"error":"helper-not-staged"}\'; fi';
            return execFn(cmd, 8000).then(function (r) {
                var parsed = parseJsonLine(r && r.stdout);
                if (parsed && parsed.error === 'helper-not-staged') {
                    return extractBinary().then(function () {
                        return execFn(runCmd, 8000);
                    }).then(function (r2) {
                        return parseJsonLine(r2 && r2.stdout) || { ok: false, error: 'unparseable-encode-reply' };
                    });
                }
                return parsed || { ok: false, error: 'unparseable-encode-reply' };
            });
        });
    }

    function restoreNow() {
        return ensureExec().then(function () {
            var cmd = 'if [ -f ' + DLL_PATH + ' ]; then DOTNET_EnableDiagnostics=0 COMPlus_EnableDiagnostics=0 ' +
                DOTNET_BIN + ' ' + DLL_PATH + ' --restore-only; ' +
                'else nsenter -t 1 -m -- umount /lib/firmware/hdmiedid 2>/dev/null || true; ' +
                'rmmod vldv_pq vldv_drm 2>/dev/null || true; rm -rf ' + WORK_DIR + '/hdmiedid; ' +
                'echo \'{"ok":true,"mounted":false,"message":"shell-fallback-restored"}\'; fi';
            return execFn(cmd, 12000).then(function (r) {
                return parseJsonLine(r && r.stdout) || { ok: false, raw: String((r && r.stdout) || '') };
            });
        });
    }

    function stopAndCleanup() {
        return stopUnitOnly().catch(function () { return { cleanStopped: false }; }).then(function (stopRes) {
            if (stopRes && stopRes.cleanStopped) {
                return { ok: true, message: 'clean-stopped-by-watcher' };
            }
            return restoreNow().catch(function () { return { ok: false }; });
        }).then(function (restoreRes) {
            if (typeof execFn !== 'function') return restoreRes;
            return execFn(buildStopCleanupCommand(), 4000).catch(function () { return null; }).then(function (cr) {
                var out = String((cr && cr.stdout) || '');
                var m = /PID1_MNT=(\d+)/.exec(out);
                restoreRes.pid1Mounted = m ? (parseInt(m[1], 10) > 0) : false;
                return restoreRes;
            });
        });
    }

    return {
        WORK_DIR: WORK_DIR,
        DLL_PATH: DLL_PATH,
        STATUS_PATH: STATUS_PATH,
        UNIT_NAME: UNIT_NAME,
        CLEAN_SENTINEL_PATH: CLEAN_SENTINEL_PATH,
        extractBinary: extractBinary,
        writeHelperConfig: writeHelperConfig,
        stopUnitOnly: stopUnitOnly,
        startWatcher: startWatcher,
        readStatus: readStatus,
        triggerManualHpd: triggerManualHpd,
        verifyEdid: verifyEdid,
        stage2Preflight: stage2Preflight,
        encodeVsvdb: encodeVsvdb,
        restoreNow: restoreNow,
        stopAndCleanup: stopAndCleanup
    };
}

module.exports = {
    WORK_DIR: WORK_DIR,
    DLL_PATH: DLL_PATH,
    STATUS_PATH: STATUS_PATH,
    UNIT_NAME: UNIT_NAME,
    CLEAN_SENTINEL_PATH: CLEAN_SENTINEL_PATH,
    RUNTIME_CONFIG_JSON: RUNTIME_CONFIG_JSON,
    shellQuote: shellQuote,
    parseJsonLine: parseJsonLine,
    buildExecStopPostCommand: buildExecStopPostCommand,
    buildStopUnitCommand: buildStopUnitCommand,
    buildStopCleanupCommand: buildStopCleanupCommand,
    createHelperManager: createHelperManager
};
