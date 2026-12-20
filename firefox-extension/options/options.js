import { checkHealth, formatSaveAck, getCachedState, getServerConfig, setServerConfig, syncState, updateRemoteConfig } from "../lib/api-client.js";

const $ = (id) => document.getElementById(id);
let cache = null;

async function hydrate() {
  const srv = await getServerConfig();
  $("oUrl").value = srv.serverUrl || "https://tsuyu.alpefe.me";
  $("oKey").value = srv.apiKey || "";
  cache = await getCachedState();
  applyCfg(cache.config);
}

function applyCfg(cfg) {
  if (!cfg) return;
  $("oAuto").value = String(cfg.extension?.autoOrganizeOnCapture ?? true);
}

$("btnTest").onclick = async () => {
  const serverUrl = $("oUrl").value.trim().replace(/\/+$/, "");
  const apiKey = $("oKey").value.trim();
  if (!serverUrl) { $("connStatus").textContent = "Indica la URL del servidor."; return; }
  $("connStatus").textContent = `probando ${serverUrl}/api/health…`;
  try {
    const h = await checkHealth({ serverUrl, apiKey });
    await setServerConfig({ serverUrl, apiKey });
    cache = await syncState({ serverUrl, apiKey });
    applyCfg(cache.config);
    const mode = h.storageMode === "local" ? "disco local" : (h.repo || "github");
    const enc = h.encoderConfigured ? " · encoder ONNX activo" : "";
    $("connStatus").textContent = `OK · ${serverUrl} · bóveda: ${mode} (${cache.items.length} elementos${enc})`;
  } catch (err) {
    $("connStatus").textContent = `error: ${err.message}`;
  }
};

$("btnSaveCfg").onclick = async () => {
  $("cfgStatus").textContent = "guardando configuración…";
  try {
    cache = await syncState();
    cache.config.extension = { ...(cache.config.extension || {}), autoOrganizeOnCapture: $("oAuto").value === "true" };
    const res = await updateRemoteConfig(cache.config);
    await syncState();
    $("cfgStatus").textContent = `OK · ${formatSaveAck(res)}`;
  } catch (err) {
    $("cfgStatus").textContent = `error: ${err.message}`;
  }
};

hydrate();
