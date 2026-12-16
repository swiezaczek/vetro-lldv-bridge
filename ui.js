'use strict';

function renderPage(version) {
    var safeVer = String(version || '0.1.0-beta.1').replace(/[^0-9A-Za-z._-]/g, '');
    return '<!DOCTYPE html>\n' +
        '<html lang="en">\n' +
        '<head>\n' +
        '<meta charset="utf-8">\n' +
        '<meta name="viewport" content="width=device-width,initial-scale=1">\n' +
        '<meta name="color-scheme" content="light dark">\n' +
        '<title>LLDV &amp; EDID Bridge</title>\n' +
        '<style>\n' +
        ':root{--bg:#0d131a;--card:#151e29;--border:#243242;--text:#e6edf5;--muted:#8fa2b8;--accent:#3b82f6;--ok:#22c55e;--warn:#f59e0b;--err:#ef4444}\n' +
        '@media (prefers-color-scheme:light){:root{--bg:#f4f6f9;--card:#ffffff;--border:#d8e0ea;--text:#131b24;--muted:#586b82;--accent:#2563eb;--ok:#15803d;--warn:#b45309;--err:#dc2626}}\n' +
        '*{box-sizing:border-box}body{margin:0;padding:18px;font:14px/1.45 system-ui,-apple-system,Segoe UI,Roboto,sans-serif;background:var(--bg);color:var(--text)}\n' +
        'h1{margin:0 0 4px;font-size:20px}p.sub{margin:0 0 16px;color:var(--muted)}\n' +
        '.grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(320px,1fr));gap:14px;margin-bottom:14px}\n' +
        '.card{background:var(--card);border:1px solid var(--border);border-radius:12px;padding:14px}\n' +
        '.card h2{margin:0 0 10px;font-size:15px}\n' +
        '.row{display:flex;align-items:center;justify-content:space-between;gap:12px;padding:7px 0;border-top:1px solid var(--border)}\n' +
        '.row:first-of-type{border-top:0}.lbl{font-weight:500}.hint{font-size:12px;color:var(--muted)}\n' +
        '.chip{display:inline-block;padding:2px 8px;border-radius:999px;font-size:12px;font-weight:600;border:1px solid var(--border)}\n' +
        '.chip.ok{color:var(--ok);border-color:var(--ok)}.chip.warn{color:var(--warn);border-color:var(--warn)}.chip.err{color:var(--err);border-color:var(--err)}\n' +
        '.presets,.ports,.actions{display:flex;flex-wrap:wrap;gap:6px;margin-top:8px}\n' +
        '.preset-btn,button{background:var(--bg);color:var(--text);border:1px solid var(--border);border-radius:8px;padding:7px 11px;font:inherit;font-size:13px;font-weight:600;cursor:pointer}\n' +
        '.preset-btn.active,button.primary{background:var(--accent);border-color:var(--accent);color:#fff}\n' +
        'button:disabled,input:disabled,select:disabled{opacity:.45;cursor:not-allowed}\n' +
        'select,input[type=number]{background:var(--bg);color:var(--text);border:1px solid var(--border);border-radius:8px;padding:5px 8px;font:inherit}\n' +
        'input[type=number]{width:92px;text-align:right}\n' +
        '.mono{font:12px/1.4 ui-monospace,Consolas,monospace;word-break:break-all}\n' +
        '.banner{display:none;margin-bottom:12px;padding:10px 12px;border-radius:10px;border:1px solid var(--warn);background:rgba(245,158,11,0.12);color:var(--warn);font-size:13px}\n' +
        '.banner.err{border-color:var(--err);background:rgba(239,68,68,0.12);color:var(--err)}\n' +
        '.banner.show{display:block}\n' +
        '.port-pill{display:inline-flex;align-items:center;gap:6px;padding:5px 9px;border:1px solid var(--border);border-radius:8px;font-size:13px}\n' +
        '.port-pill.locked{opacity:.65;border-style:dashed}\n' +
        'pre{margin:8px 0 0;padding:10px;background:var(--bg);border:1px solid var(--border);border-radius:8px;max-height:200px;overflow:auto;font:12px/1.4 ui-monospace,Consolas,monospace;white-space:pre-wrap}\n' +
        '#msg{margin-top:8px;font-size:13px;min-height:18px;color:var(--muted)}\n' +
        '</style>\n' +
        '</head>\n' +
        '<body>\n' +
        '<h1>LLDV &amp; EDID Bridge <span class="hint">v' + safeVer + '</span></h1>\n' +
        '<p class="sub">100% RAM-only zero-kmod HDMI EDID Block 2 Dolby Vision v2 LLDV VSVDB spoofing &amp; eARC-safe HPD pulse (orthogonal to vetro-audio-bridge Block 1 audio).</p>\n' +
        '<div id="warnMode20" class="banner" role="alert">HDMI 2.0 mode detected on a target port (Input Signal Plus OFF). For full 4K60/120 12-bit LLDV, enable Input Signal Plus on the TV for that HDMI port.</div>\n' +
        '<div id="warnSpi" class="banner" role="alert">High MICOM SPI DATA_RELOAD count in this boot session. Avoid rapid repeated EDID changes to protect MICOM SPI flash.</div>\n' +
        '<div class="grid">\n' +
        '  <div class="card">\n' +
        '    <h2>Live Status &amp; Coexistence</h2>\n' +
        '    <div class="row"><span class="lbl">Engine State</span><span id="stState" class="chip">Loading...</span></div>\n' +
        '    <div class="row"><span class="lbl">PID 1 /lib/firmware/hdmiedid</span><span id="stMounted" class="chip">-</span></div>\n' +
        '    <div class="row"><span class="lbl">Audio Bridge Coexistence</span><span id="stAudio" class="chip">-</span></div>\n' +
        '    <div class="row"><span class="lbl">Active HDMI Input</span><span id="stPort">-</span></div>\n' +
        '    <div class="row"><span class="lbl">MICOM SPI Reload Count</span><span id="stReloads" class="chip">0</span></div>\n' +
        '    <div class="row"><span class="lbl">Last HPD Pulse</span><span id="stHpd" class="mono">-</span></div>\n' +
        '    <div class="row"><span class="lbl">Stage 2 DRM Hook (vldv_drm)</span><span id="stStage2" class="chip">off</span></div>\n' +
        '    <div class="row"><span class="lbl">Block 2 DV v2 VSVDB (12 B)</span><span id="stVsvdb" class="mono">-</span></div>\n' +
        '    <div class="row"><span class="lbl">Synced DRM InfoFrame (27 B)</span><span id="stDrm" class="mono">-</span></div>\n' +
        '    <div class="actions">\n' +
        '      <button id="btnRefresh">Refresh</button>\n' +
        '      <button id="btnVerify">Verify EDID (VIDIOC_G_EDID)</button>\n' +
        '      <button id="btnRestore">Restore Stock Now</button>\n' +
        '    </div>\n' +
        '    <div id="msg"></div>\n' +
        '  </div>\n' +
        '  <div class="card">\n' +
        '    <h2>Stage 1 — Block 2 LLDV VSVDB &amp; HPD</h2>\n' +
        '    <div class="row"><div><div class="lbl">Enable EDID Block 2 Spoof <span class="chip ok">Zero-Kmod</span></div><div class="hint">RAM bind-mount + DATA_RELOAD only on config change (0 reloads while idle)</div></div><input type="checkbox" id="cfgEnabled"></div>\n' +
        '    <div class="presets">\n' +
        '      <button id="btnP1000" class="preset-btn">S90C 1000 nit</button>\n' +
        '      <button id="btnP1100" class="preset-btn">1100 nit</button>\n' +
        '      <button id="btnP1300" class="preset-btn">1300 nit</button>\n' +
        '      <button id="btnP1500" class="preset-btn">1500 nit</button>\n' +
        '      <button id="btnPCustom" class="preset-btn">Custom</button>\n' +
        '    </div>\n' +
        '    <div class="row"><div><div class="lbl">Custom Max / Min Luminance (nits)</div><div class="hint">100..4000 nits / 0.000..0.100 nits (default 1000 / 0.005)</div></div><div><input type="number" id="cfgMaxNits" min="100" max="4000" step="50"> <input type="number" id="cfgMinNits" min="0" max="0.1" step="0.001"></div></div>\n' +
        '    <div class="row"><div><div class="lbl">Color Primaries &amp; Interface</div><div class="hint">DCI-P3 D65 + LLDV-only forces Apple TV / Shield / Xbox into 12-bit 4:2:2 LLDV</div></div><div><select id="cfgColor"><option value="dci-p3">DCI-P3 D65</option><option value="bt2020">BT.2020</option></select> <select id="cfgIface"><option value="lldv-only">LLDV-only (Recommended)</option><option value="lldv-hdmi">LLDV + HDMI</option><option value="std-lldv">Std + LLDV</option></select></div></div>\n' +
        '    <div class="row"><div><div class="lbl">Target HDMI Source Ports</div><div class="hint">HDMI 3 (eARC) is hard-blocked from HPD to protect soundbar/AVR link</div></div><div class="ports"><label class="port-pill"><input type="checkbox" id="p1"> HDMI 1</label><label class="port-pill"><input type="checkbox" id="p2"> HDMI 2</label><label class="port-pill locked"><input type="checkbox" id="p3" disabled> HDMI 3 <span class="chip err">eARC</span></label><label class="port-pill"><input type="checkbox" id="p4"> HDMI 4</label></div></div>\n' +
        '    <div class="row"><div><div class="lbl">Promote HDMI 2.0 Extension Flag (0x7E=0x03)</div><div class="hint">Default Off (2.1FS / Input Signal Plus only). Enable only if a port must stay in 2.0 mode.</div></div><input type="checkbox" id="cfgPromote20"></div>\n' +
        '    <div class="row"><div><div class="lbl">Auto-HPD Pulse on Active Source (1500 ms)</div><div class="hint">One-shot zero-kmod 0x00A009C7 pulse on active HDMI 1/2/4 after EDID change (never HDMI 3 eARC)</div></div><input type="checkbox" id="cfgAutoHpd"></div>\n' +
        '    <div class="row"><div><div class="lbl">Manual Zero-Kmod HPD Pulse</div><div class="hint">Forces source to re-read EDID without unplugging cable</div></div><div class="actions"><button id="btnHpd1">HPD HDMI 1</button><button id="btnHpd2">HPD HDMI 2</button><button id="btnHpd3" disabled title="eARC HPD blocked">HDMI 3 eARC</button><button id="btnHpd4">HPD HDMI 4</button></div></div>\n' +
        '    <div class="row"><div><div class="lbl">Stage 2 — HDR10 DRM InfoFrame <span class="chip warn">Opt-In Kmod</span></div><div class="hint">Default Off (Stage 1 stays 100% zero-kmod). Opt-in RAM-only vldv_drm.ko hooks INFO_FRAME_DRM with clean rmmod &amp; 0 DATA_RELOADs.</div></div><select id="cfgDrmMode"><option value="off">Off (Stage 1 Zero-Kmod)</option><option value="auto-lldv">Auto LLDV (DV VSIF Latch)</option><option value="force-hdr10">Force Custom HDR10 (Override)</option></select></div>\n' +
        '    <div class="row"><div><div class="lbl">DRM MaxCLL / MaxFALL (nits) &amp; Latch (ms)</div><div class="hint">Synced with HDR10 DRM InfoFrame; changing these reloads vldv_drm in RAM with 0 MICOM SPI DATA_RELOADs</div></div><div><input type="number" id="cfgMaxCll" min="0" max="10000" step="50"> <input type="number" id="cfgMaxFall" min="0" max="10000" step="50"> <input type="number" id="cfgLatchMs" min="200" max="5000" step="100"></div></div>\n' +
        '    <div class="actions"><button id="btnSave" class="primary">Apply Settings</button><button id="btnPreflight">Stage 2 Preflight (Read-Only)</button></div>\n' +
        '  </div>\n' +
        '</div>\n' +
        '<div class="card">\n' +
        '  <h2>Verification &amp; Diagnostics</h2>\n' +
        '  <div class="actions"><button id="btnDiag">Collect Read-Only Diagnostics</button></div>\n' +
        '  <pre id="diagOut">Click Verify EDID or Collect Diagnostics to inspect live state.</pre>\n' +
        '</div>\n' +
        '<script>\n' +
        '(function(){\n' +
        '  var base = location.pathname.replace(/\\/ui\\/?$/, "");\n' +
        '  var curPreset = "s90c-1000";\n' +
        '  function $(id){ return document.getElementById(id); }\n' +
        '  function setMsg(t){ $("msg").textContent = t || ""; }\n' +
        '  function api(method, sub, body){\n' +
        '    var opts = { method: method, headers: {} };\n' +
        '    if (body !== undefined){ opts.headers["Content-Type"] = "application/json"; opts.body = JSON.stringify(body); }\n' +
        '    return fetch(base + "/" + sub, opts).then(function(r){\n' +
        '      return r.json().then(function(j){ if (!r.ok) throw new Error(j && j.error || ("HTTP " + r.status)); return j; });\n' +
        '    });\n' +
        '  }\n' +
        '  function setActivePresetBtn(p){\n' +
        '    curPreset = p;\n' +
        '    var map = { "s90c-1000":"btnP1000", "s90c-1100":"btnP1100", "s90c-1300":"btnP1300", "s90c-1500":"btnP1500", "custom":"btnPCustom" };\n' +
        '    for (var k in map){ var el = $(map[k]); if (el) el.className = "preset-btn" + (k === p ? " active" : ""); }\n' +
        '    var isCustom = p === "custom";\n' +
        '    $("cfgMaxNits").disabled = !isCustom;\n' +
        '    $("cfgMinNits").disabled = !isCustom;\n' +
        '  }\n' +
        '  function renderStatus(st){\n' +
        '    var state = st.state || "stopped";\n' +
        '    var chip = $("stState");\n' +
        '    chip.textContent = state + (st.reason ? " · " + st.reason : "");\n' +
        '    chip.className = "chip " + (state === "active" ? "ok" : (state === "error" || state === "preflight-blocked" ? "err" : "warn"));\n' +
        '    $("stMounted").textContent = st.mounted ? "RAM bind-mounted" : "stock (unmounted)";\n' +
        '    $("stMounted").className = "chip " + (st.mounted ? "ok" : "");\n' +
        '    $("stAudio").textContent = "audio-bridge: " + (st.audioBridgeState || "inactive");\n' +
        '    $("stPort").textContent = st.activePort ? ("HDMI " + st.activePort) : "TV App / None";\n' +
        '    $("stReloads").textContent = String(st.reloadCount || 0);\n' +
        '    $("stReloads").className = "chip " + (st.reloadSpiWarning ? "warn" : "ok");\n' +
        '    $("warnSpi").className = "banner" + (st.reloadSpiWarning ? " show" : "");\n' +
        '    $("stHpd").textContent = st.lastHpdStatus || "none";\n' +
        '    var s2Chip = $("stStage2");\n' +
        '    var s2State = st.stage2State || "off";\n' +
        '    s2Chip.textContent = s2State + (st.stage2Reason ? " · " + st.stage2Reason : "") + (st.stage2ModuleLoaded ? " [loaded]" : "");\n' +
        '    s2Chip.className = "chip " + (s2State === "active" ? "ok" : (s2State === "error" || s2State === "preflight-blocked" ? "err" : (s2State === "off" ? "" : "warn")));\n' +
        '    $("stVsvdb").textContent = st.vsvdbHex || "-";\n' +
        '    $("stDrm").textContent = st.drmInfoFrameHex || "-";\n' +
        '    var cfg = st.config || {};\n' +
        '    $("cfgEnabled").checked = Boolean(cfg.enabled);\n' +
        '    setActivePresetBtn(cfg.preset || "s90c-1000");\n' +
        '    $("cfgMaxNits").value = cfg.customMaxNits != null ? cfg.customMaxNits : 1000;\n' +
        '    $("cfgMinNits").value = cfg.customMinNits != null ? cfg.customMinNits : 0.005;\n' +
        '    $("cfgColor").value = cfg.colorSpace || "dci-p3";\n' +
        '    $("cfgIface").value = cfg.interfaceMode || "lldv-only";\n' +
        '    var ports = Array.isArray(cfg.targetPorts) ? cfg.targetPorts : [1,2,4];\n' +
        '    $("p1").checked = ports.indexOf(1) >= 0;\n' +
        '    $("p2").checked = ports.indexOf(2) >= 0;\n' +
        '    $("p3").checked = false;\n' +
        '    $("p4").checked = ports.indexOf(4) >= 0;\n' +
        '    $("cfgPromote20").checked = Boolean(cfg.promote20ExtFlag);\n' +
        '    $("cfgAutoHpd").checked = cfg.autoHpd !== false;\n' +
        '    $("cfgDrmMode").value = cfg.drmInfoFrameMode || "off";\n' +
        '    $("cfgMaxCll").value = cfg.maxCll != null ? cfg.maxCll : 1000;\n' +
        '    $("cfgMaxFall").value = cfg.maxFall != null ? cfg.maxFall : 400;\n' +
        '    $("cfgLatchMs").value = cfg.drmLatchMs != null ? cfg.drmLatchMs : 1000;\n' +
        '  }\n' +
        '  function loadStatus(){ return api("GET", "status").then(renderStatus, function(e){ setMsg("Status error: " + e.message); }); }\n' +
        '  function readForm(){\n' +
        '    var ports = [];\n' +
        '    if ($("p1").checked) ports.push(1);\n' +
        '    if ($("p2").checked) ports.push(2);\n' +
        '    if ($("p4").checked) ports.push(4);\n' +
        '    return {\n' +
        '      enabled: $("cfgEnabled").checked,\n' +
        '      preset: curPreset,\n' +
        '      customMaxNits: Number($("cfgMaxNits").value || 1000),\n' +
        '      customMinNits: Number($("cfgMinNits").value || 0.005),\n' +
        '      colorSpace: $("cfgColor").value,\n' +
        '      interfaceMode: $("cfgIface").value,\n' +
        '      targetPorts: ports,\n' +
        '      promote20ExtFlag: $("cfgPromote20").checked,\n' +
        '      autoHpd: $("cfgAutoHpd").checked,\n' +
        '      drmInfoFrameMode: $("cfgDrmMode").value,\n' +
        '      maxCll: Number($("cfgMaxCll").value || 1000),\n' +
        '      maxFall: Number($("cfgMaxFall").value || 400),\n' +
        '      drmLatchMs: Number($("cfgLatchMs").value || 1000)\n' +
        '    };\n' +
        '  }\n' +
        '  $("btnP1000").addEventListener("click", function(){ setActivePresetBtn("s90c-1000"); $("cfgMaxNits").value = 1000; $("cfgMaxCll").value = 1000; });\n' +
        '  $("btnP1100").addEventListener("click", function(){ setActivePresetBtn("s90c-1100"); $("cfgMaxNits").value = 1100; $("cfgMaxCll").value = 1100; });\n' +
        '  $("btnP1300").addEventListener("click", function(){ setActivePresetBtn("s90c-1300"); $("cfgMaxNits").value = 1300; $("cfgMaxCll").value = 1300; });\n' +
        '  $("btnP1500").addEventListener("click", function(){ setActivePresetBtn("s90c-1500"); $("cfgMaxNits").value = 1500; $("cfgMaxCll").value = 1500; });\n' +
        '  $("btnPCustom").addEventListener("click", function(){ setActivePresetBtn("custom"); });\n' +
        '  $("btnSave").addEventListener("click", function(){\n' +
        '    setMsg("Applying...");\n' +
        '    api("POST", "config", readForm()).then(function(st){ renderStatus(st); setMsg("Settings applied."); }, function(e){ setMsg("Apply failed: " + e.message); });\n' +
        '  });\n' +
        '  $("btnRefresh").addEventListener("click", function(){ setMsg("Refreshing..."); loadStatus().then(function(){ setMsg("Updated."); }); });\n' +
        '  $("btnRestore").addEventListener("click", function(){\n' +
        '    setMsg("Restoring stock EDID...");\n' +
        '    api("POST", "restore", {}).then(function(r){ setMsg("Restored: " + (r.message || "ok")); return loadStatus(); }, function(e){ setMsg("Restore failed: " + e.message); });\n' +
        '  });\n' +
        '  $("btnVerify").addEventListener("click", function(){\n' +
        '    setMsg("Running VIDIOC_G_EDID verify...");\n' +
        '    api("POST", "verify", {}).then(function(r){\n' +
        '      $("diagOut").textContent = JSON.stringify(r, null, 2);\n' +
        '      var has20 = Array.isArray(r.ports) && r.ports.some(function(p){ return p.detectedMode === "2.0"; });\n' +
        '      $("warnMode20").className = "banner" + (has20 ? " show" : "");\n' +
        '      setMsg("Verify complete.");\n' +
        '    }, function(e){ setMsg("Verify failed: " + e.message); });\n' +
        '  });\n' +
        '  $("btnPreflight").addEventListener("click", function(){\n' +
        '    setMsg("Running Stage 2 read-only ELF preflight...");\n' +
        '    api("POST", "stage2/preflight", {}).then(function(r){\n' +
        '      $("diagOut").textContent = JSON.stringify(r, null, 2);\n' +
        '      setMsg("Preflight: " + (r.ok ? "ready (" + (r.firmwareKey || "ok") + ")" : (r.reason || r.error || "blocked")));\n' +
        '    }, function(e){ setMsg("Preflight failed: " + e.message); });\n' +
        '  });\n' +
        '  $("btnDiag").addEventListener("click", function(){\n' +
        '    setMsg("Collecting diagnostics...");\n' +
        '    api("POST", "diagnostics/report", {}).then(function(r){ $("diagOut").textContent = r.report || ""; setMsg("Diagnostics ready."); }, function(e){ setMsg("Diagnostics failed: " + e.message); });\n' +
        '  });\n' +
        '  [1, 2, 4].forEach(function(port){\n' +
        '    $("btnHpd" + port).addEventListener("click", function(){\n' +
        '      setMsg("Pulsing HPD on HDMI " + port + "...");\n' +
        '      api("POST", "hpd", { port: port }).then(function(r){ setMsg("HPD HDMI " + port + ": " + (r.status || "ok")); loadStatus(); }, function(e){ setMsg("HPD error: " + e.message); });\n' +
        '    });\n' +
        '  });\n' +
        '  loadStatus();\n' +
        '})();\n' +
        '</script>\n' +
        '</body>\n' +
        '</html>\n';
}

module.exports = {
    renderPage: renderPage
};
