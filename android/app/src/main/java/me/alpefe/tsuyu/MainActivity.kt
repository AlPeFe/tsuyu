package me.alpefe.tsuyu

import android.annotation.SuppressLint
import android.app.Activity
import android.content.Intent
import android.net.Uri
import android.os.Bundle
import android.view.View
import android.webkit.ValueCallback
import android.webkit.WebChromeClient
import android.webkit.WebResourceRequest
import android.webkit.WebSettings
import android.webkit.WebView
import android.webkit.WebViewClient
import android.widget.Button
import android.widget.CheckBox
import android.widget.EditText
import android.widget.ScrollView
import android.widget.TextView
import java.net.URI
import java.util.concurrent.Executors

class MainActivity : Activity() {

    companion object {
        const val EXTRA_OPEN_SETTINGS = "open_settings"
        private const val REQ_FILE_CHOOSER = 4001
    }

    private val executor = Executors.newSingleThreadExecutor()
    private lateinit var webView: WebView
    private lateinit var settingsPane: ScrollView
    private lateinit var tvHostPill: TextView
    private lateinit var etServerUrl: EditText
    private lateinit var etApiKey: EditText
    private lateinit var cbQuickShare: CheckBox
    private lateinit var tvStatus: TextView
    private lateinit var btnTestSave: Button
    private lateinit var btnOpenWeb: Button
    private lateinit var btnToggleSettings: Button
    private lateinit var btnReload: Button

    private var fileCallback: ValueCallback<Array<Uri>>? = null
    private var showingSettings = true

    @SuppressLint("SetJavaScriptEnabled")
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_main)

        webView = findViewById(R.id.webView)
        settingsPane = findViewById(R.id.settingsPane)
        tvHostPill = findViewById(R.id.tvHostPill)
        etServerUrl = findViewById(R.id.etServerUrl)
        etApiKey = findViewById(R.id.etApiKey)
        cbQuickShare = findViewById(R.id.cbQuickShare)
        tvStatus = findViewById(R.id.tvStatus)
        btnTestSave = findViewById(R.id.btnTestSave)
        btnOpenWeb = findViewById(R.id.btnOpenWeb)
        btnToggleSettings = findViewById(R.id.btnToggleSettings)
        btnReload = findViewById(R.id.btnReload)

        setupWebView()
        hydrateFields()

        btnToggleSettings.setOnClickListener {
            if (showingSettings && TsuyuPrefs.getServerUrl(this).isNotEmpty()) {
                openWebArchive()
            } else {
                showSettings()
            }
        }

        btnReload.setOnClickListener {
            if (!showingSettings) webView.reload()
        }

        btnOpenWeb.setOnClickListener {
            openWebArchive()
        }

        btnTestSave.setOnClickListener {
            testAndSave()
        }

        val openSettings = intent?.getBooleanExtra(EXTRA_OPEN_SETTINGS, false) == true
        if (!openSettings && TsuyuPrefs.getServerUrl(this).isNotEmpty()) {
            openWebArchive()
        } else {
            showSettings()
        }
    }

    @SuppressLint("SetJavaScriptEnabled")
    private fun setupWebView() {
        webView.settings.apply {
            javaScriptEnabled = true
            domStorageEnabled = true
            allowFileAccess = false
            allowContentAccess = true
            mixedContentMode = WebSettings.MIXED_CONTENT_NEVER_ALLOW
            loadWithOverviewMode = true
            useWideViewPort = true
        }

        webView.webViewClient = object : WebViewClient() {
            override fun shouldOverrideUrlLoading(view: WebView?, request: WebResourceRequest?): Boolean {
                val target = request?.url ?: return false
                val configuredHost = try {
                    URI(TsuyuPrefs.getServerUrl(this@MainActivity)).host
                } catch (_: Exception) {
                    null
                }
                if (configuredHost != null && target.host.equals(configuredHost, ignoreCase = true)) {
                    return false
                }
                // External links open in the user's browser
                try {
                    startActivity(Intent(Intent.ACTION_VIEW, target))
                } catch (_: Exception) {
                }
                return true
            }

            override fun onPageFinished(view: WebView?, url: String?) {
                val apiKey = TsuyuPrefs.getApiKey(this@MainActivity)
                if (apiKey.isNotEmpty() && view != null) {
                    val escaped = apiKey.replace("\\", "\\\\").replace("'", "\\'")
                    view.evaluateJavascript(
                        "try{if(localStorage.getItem('tsuyu_api_key_v1')!=='$escaped'){localStorage.setItem('tsuyu_api_key_v1','$escaped');location.reload();}}catch(e){}",
                        null,
                    )
                }
            }
        }

        webView.webChromeClient = object : WebChromeClient() {
            override fun onShowFileChooser(
                webView: WebView?,
                filePathCallback: ValueCallback<Array<Uri>>?,
                fileChooserParams: FileChooserParams?,
            ): Boolean {
                fileCallback?.onReceiveValue(null)
                fileCallback = filePathCallback
                return try {
                    val intent = fileChooserParams?.createIntent() ?: Intent(Intent.ACTION_GET_CONTENT).apply {
                        addCategory(Intent.CATEGORY_OPENABLE)
                        type = "*/*"
                    }
                    @Suppress("DEPRECATION")
                    startActivityForResult(intent, REQ_FILE_CHOOSER)
                    true
                } catch (_: Exception) {
                    fileCallback = null
                    false
                }
            }
        }
    }

    @Deprecated("Deprecated in Java")
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        if (requestCode == REQ_FILE_CHOOSER) {
            val result = if (resultCode == RESULT_OK && data != null) {
                WebChromeClient.FileChooserParams.parseResult(resultCode, data)
            } else {
                null
            }
            fileCallback?.onReceiveValue(result)
            fileCallback = null
            return
        }
        super.onActivityResult(requestCode, resultCode, data)
    }

    private fun hydrateFields() {
        val url = TsuyuPrefs.getServerUrl(this)
        etServerUrl.setText(url)
        etApiKey.setText(TsuyuPrefs.getApiKey(this))
        cbQuickShare.isChecked = TsuyuPrefs.isQuickShare(this)
        updateHostPill(url)
        btnOpenWeb.visibility = if (url.isNotEmpty()) View.VISIBLE else View.GONE
    }

    private fun updateHostPill(url: String) {
        val host = try {
            URI(url).host ?: ""
        } catch (_: Exception) {
            ""
        }
        tvHostPill.text = if (host.isNotEmpty()) host else "sin configurar"
    }

    private fun showSettings() {
        showingSettings = true
        hydrateFields()
        webView.visibility = View.GONE
        settingsPane.visibility = View.VISIBLE
        btnReload.visibility = View.GONE
        btnToggleSettings.text = if (TsuyuPrefs.getServerUrl(this).isNotEmpty()) "archivo" else "config"
    }

    private fun openWebArchive() {
        val url = TsuyuPrefs.getServerUrl(this)
        if (url.isEmpty()) {
            showSettings()
            return
        }
        showingSettings = false
        settingsPane.visibility = View.GONE
        webView.visibility = View.VISIBLE
        btnReload.visibility = View.VISIBLE
        btnToggleSettings.text = "config"
        updateHostPill(url)

        val headers = mutableMapOf<String, String>()
        val key = TsuyuPrefs.getApiKey(this)
        if (key.isNotEmpty()) headers["Authorization"] = "Bearer $key"
        webView.loadUrl(url, headers)
    }

    private fun testAndSave() {
        var url = etServerUrl.text.toString().trim().trimEnd('/')
        if (url.isNotEmpty() && !url.startsWith("http://") && !url.startsWith("https://")) {
            url = "https://$url"
            etServerUrl.setText(url)
        }
        val apiKey = etApiKey.text.toString().trim()
        val quickShare = cbQuickShare.isChecked

        if (url.isEmpty()) {
            tvStatus.setTextColor(getColor(R.color.danger))
            tvStatus.text = "Introduce la URL de tu servidor (ej. https://tsuyu.alpefe.me)"
            return
        }

        btnTestSave.isEnabled = false
        tvStatus.setTextColor(getColor(R.color.muted))
        tvStatus.text = "Probando $url/api/health…"

        executor.execute {
            try {
                val health = TsuyuApi.checkHealth(url, apiKey)
                val state = TsuyuApi.fetchState(url, apiKey)
                TsuyuPrefs.saveConnection(this, url, apiKey, quickShare)
                TsuyuPrefs.saveCollections(this, state.collections)

                val modeLabel = if (health.storageMode == "local") "disco local" else health.repo.ifBlank { "github" }
                val encLabel = if (health.encoderConfigured) " · ONNX activo" else ""

                runOnUiThread {
                    btnTestSave.isEnabled = true
                    btnOpenWeb.visibility = View.VISIBLE
                    updateHostPill(url)
                    tvStatus.setTextColor(getColor(R.color.led))
                    tvStatus.text = "OK · conectado ($modeLabel · ${state.itemCount} elementos$encLabel)"
                }
            } catch (e: Exception) {
                runOnUiThread {
                    btnTestSave.isEnabled = true
                    tvStatus.setTextColor(getColor(R.color.danger))
                    tvStatus.text = "Error: ${e.message ?: e.javaClass.simpleName}"
                }
            }
        }
    }

    @Deprecated("Deprecated in Java")
    override fun onBackPressed() {
        if (!showingSettings && webView.canGoBack()) {
            webView.goBack()
            return
        }
        @Suppress("DEPRECATION")
        super.onBackPressed()
    }

    override fun onDestroy() {
        super.onDestroy()
        executor.shutdown()
    }
}
