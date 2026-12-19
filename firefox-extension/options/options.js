import { checkHealth, getCachedState, getServerConfig, setServerConfig, syncState, updateRemoteConfig } from "../lib/api-client.js";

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
  $("oMode").value = cfg.agent?.mode || "hybrid";
  $("oAuto").value = String(cfg.extension?.autoOrganizeOnCapture ?? true);
}

$("btnTest").onclick = async () => {
  const serverUrl = $("oUrl").value.trim().replace(/\/+$/, "");
  const apiKey = $("oKey").value.trim();
  if (!serverUrl) { $("connStatus").textContent = "Indica la URL DNS del servidor."; return; }
  $("connStatus").textContent = `probando ${serverUrl}/api/health…`;
  try {
    const h = await checkHealth({ serverUrl, apiKey });
    await setServerConfig({ serverUrl, apiKey });
    cache = await syncState({ serverUrl, apiKey });
    applyCfg(cache.config);
    $("connStatus").textContent = `OK  conectado a ${serverUrl} · repo privado: ${cache.repo} (${cache.items.length} marcadores · auth=${h.authRequired})`;
  } catch (err) {
    $("connStatus").textContent = `error: ${err.message}`;
  }
};

$("btnSaveCfg").onclick = async () => {
  $("cfgStatus").textContent = "guardando .tsuyu/config.json…";
  try {
    cache = await syncState();
    cache.config.agent = { ...(cache.config.agent || {}), mode: $("oMode").value };
    cache.config.extension = { ...(cache.config.extension || {}), autoOrganizeOnCapture: $("oAuto").value === "true" };
    const res = await updateRemoteConfig(cache.config);
    await syncState();
    $("cfgStatus").textContent = `OK  guardado en GitHub (${res.commit.commitSha.slice(0, 7)})`;
  } catch (err) {
    $("cfgStatus").textContent = `error: ${err.message}`;
  }
};

hydrate();
