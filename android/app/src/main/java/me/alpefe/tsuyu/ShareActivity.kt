package me.alpefe.tsuyu

import android.app.Activity
import android.content.Intent
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.provider.OpenableColumns
import android.view.View
import android.widget.ArrayAdapter
import android.widget.Button
import android.widget.CheckBox
import android.widget.EditText
import android.widget.FrameLayout
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.Spinner
import android.widget.TextView
import android.widget.Toast
import java.io.ByteArrayOutputStream
import java.util.concurrent.Executors

class ShareActivity : Activity() {

    private val executor = Executors.newSingleThreadExecutor()

    private lateinit var tvPlatformPill: TextView
    private lateinit var unconfiguredBox: LinearLayout
    private lateinit var shareForm: LinearLayout
    private lateinit var ivPreview: ImageView
    private lateinit var tvSharedTarget: TextView
    private lateinit var etShareTitle: EditText
    private lateinit var spCollection: Spinner
    private lateinit var etShareNote: EditText
    private lateinit var cbShareFav: CheckBox
    private lateinit var tvShareMsg: TextView
    private lateinit var btnShareSave: Button

    private var sharedUrl: String = ""
    private var sharedUris: List<Uri> = emptyList()
    private var sharedMimeType: String = ""
    private var collections: List<TsuyuCollection> = emptyList()

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_share)

        tvPlatformPill = findViewById(R.id.tvPlatformPill)
        unconfiguredBox = findViewById(R.id.unconfiguredBox)
        shareForm = findViewById(R.id.shareForm)
        ivPreview = findViewById(R.id.ivPreview)
        tvSharedTarget = findViewById(R.id.tvSharedTarget)
        etShareTitle = findViewById(R.id.etShareTitle)
        spCollection = findViewById(R.id.spCollection)
        etShareNote = findViewById(R.id.etShareNote)
        cbShareFav = findViewById(R.id.cbShareFav)
        tvShareMsg = findViewById(R.id.tvShareMsg)
        btnShareSave = findViewById(R.id.btnShareSave)

        findViewById<FrameLayout>(R.id.shareScrim).setOnClickListener { finish() }
        findViewById<Button>(R.id.btnCloseShare).setOnClickListener { finish() }
        findViewById<Button>(R.id.btnOpenConfigFromShare).setOnClickListener {
            startActivity(Intent(this, MainActivity::class.java).putExtra(MainActivity.EXTRA_OPEN_SETTINGS, true))
            finish()
        }

        val serverUrl = TsuyuPrefs.getServerUrl(this)
        if (serverUrl.isEmpty()) {
            tvPlatformPill.text = "CONFIG"
            unconfiguredBox.visibility = View.VISIBLE
            shareForm.visibility = View.GONE
            return
        }

        parseIncomingIntent(intent)
        bindCollections(TsuyuPrefs.getCollections(this))
        refreshCollectionsQuietly(serverUrl, TsuyuPrefs.getApiKey(this))

        btnShareSave.setOnClickListener { submitShare() }

        // If user enabled 1-tap instant share, submit right away and close
        if (TsuyuPrefs.isQuickShare(this)) {
            submitShare()
        }
    }

    private fun parseIncomingIntent(incoming: Intent?) {
        if (incoming == null) return
        sharedMimeType = incoming.type ?: ""
        val action = incoming.action

        val subject = incoming.getStringExtra(Intent.EXTRA_SUBJECT)?.trim() ?: ""
        val rawText = incoming.getStringExtra(Intent.EXTRA_TEXT)?.trim() ?: ""
        val parsed = TsuyuApi.extractUrlAndRemainder(rawText)

        sharedUrl = parsed.url

        val uris = mutableListOf<Uri>()
        if (action == Intent.ACTION_SEND) {
            val single = if (Build.VERSION.SDK_INT >= 33) {
                incoming.getParcelableExtra(Intent.EXTRA_STREAM, Uri::class.java)
            } else {
                @Suppress("DEPRECATION")
                incoming.getParcelableExtra(Intent.EXTRA_STREAM)
            }
            if (single != null) uris.add(single)
        } else if (action == Intent.ACTION_SEND_MULTIPLE) {
            val multi = if (Build.VERSION.SDK_INT >= 33) {
                incoming.getParcelableArrayListExtra(Intent.EXTRA_STREAM, Uri::class.java)
            } else {
                @Suppress("DEPRECATION")
                incoming.getParcelableArrayListExtra(Intent.EXTRA_STREAM)
            }
            if (multi != null) uris.addAll(multi)
        }
        sharedUris = uris

        if (sharedUris.isNotEmpty()) {
            val firstUri = sharedUris.first()
            val firstMime = contentResolver.getType(firstUri) ?: sharedMimeType
            val isImage = firstMime.startsWith("image/")
            tvPlatformPill.text = if (sharedUris.size > 1) "${sharedUris.size} ARCHIVOS" else if (isImage) "IMAGEN" else "ARCHIVO"

            if (isImage) {
                try {
                    contentResolver.openInputStream(firstUri)?.use { stream ->
                        val bmp = BitmapFactory.decodeStream(stream)
                        if (bmp != null) {
                            ivPreview.setImageBitmap(bmp)
                            ivPreview.visibility = View.VISIBLE
                        }
                    }
                } catch (_: Exception) {
                }
            }
            val names = sharedUris.joinToString(", ") { queryDisplayName(it) }
            tvSharedTarget.text = names
            tvSharedTarget.visibility = View.VISIBLE
            etShareTitle.setText(subject.ifBlank { queryDisplayName(firstUri).substringBeforeLast('.') })
            if (rawText.isNotEmpty()) etShareNote.setText(rawText)
        } else if (sharedUrl.isNotEmpty()) {
            tvPlatformPill.text = parsed.platform
            tvSharedTarget.text = sharedUrl
            tvSharedTarget.visibility = View.VISIBLE
            val bestTitle = subject.ifBlank { parsed.remainder }
            if (bestTitle.isNotEmpty()) etShareTitle.setText(bestTitle)
        } else {
            tvPlatformPill.text = "NOTA"
            if (subject.isNotEmpty()) etShareTitle.setText(subject)
            etShareNote.setText(rawText)
        }
    }

    private fun bindCollections(cols: List<TsuyuCollection>) {
        collections = cols
        val labels = mutableListOf("Automático (IA)")
        labels.addAll(cols.map { it.title })
        val adapter = ArrayAdapter(this, android.R.layout.simple_spinner_item, labels).apply {
            setDropDownViewResource(android.R.layout.simple_spinner_dropdown_item)
        }
        val prevIdx = spCollection.selectedItemPosition
        spCollection.adapter = adapter
        if (prevIdx in 0 until labels.size) spCollection.setSelection(prevIdx)
    }

    private fun refreshCollectionsQuietly(serverUrl: String, apiKey: String) {
        executor.execute {
            try {
                val state = TsuyuApi.fetchState(serverUrl, apiKey)
                TsuyuPrefs.saveCollections(this, state.collections)
                runOnUiThread { bindCollections(state.collections) }
            } catch (_: Exception) {
            }
        }
    }

    private fun submitShare() {
        val serverUrl = TsuyuPrefs.getServerUrl(this)
        val apiKey = TsuyuPrefs.getApiKey(this)
        val title = etShareTitle.text.toString().trim()
        val noteInput = etShareNote.text.toString().trim()
        val favorite = cbShareFav.isChecked
        val selIdx = spCollection.selectedItemPosition
        val selectedColId = if (selIdx > 0 && selIdx - 1 < collections.size) collections[selIdx - 1].id else null

        if (sharedUrl.isBlank() && sharedUris.isEmpty() && title.isBlank() && noteInput.isBlank()) {
            tvShareMsg.setTextColor(getColor(R.color.danger))
            tvShareMsg.text = "No hay contenido para guardar."
            return
        }

        btnShareSave.isEnabled = false
        tvShareMsg.setTextColor(getColor(R.color.muted))
        tvShareMsg.text = if (sharedUris.isNotEmpty()) "Subiendo adjunto(s)…" else "Enviando a tsuyu…"

        executor.execute {
            try {
                val noteBuilder = StringBuilder()
                if (noteInput.isNotEmpty()) noteBuilder.append(noteInput)

                var hasImages = false
                for (uri in sharedUris) {
                    val mime = contentResolver.getType(uri) ?: sharedMimeType.ifBlank { "application/octet-stream" }
                    val displayName = queryDisplayName(uri)
                    val payloadBytes = readUriBytesWithImageResize(uri, mime)
                    val uploadMime = if (mime.startsWith("image/") && payloadBytes.second) "image/jpeg" else mime
                    val uploadName = if (payloadBytes.second && !displayName.endsWith(".jpg", ignoreCase = true)) {
                        "${displayName.substringBeforeLast('.')}.jpg"
                    } else {
                        displayName
                    }

                    val uploaded = TsuyuApi.uploadAttachment(
                        serverUrl = serverUrl,
                        apiKey = apiKey,
                        bytes = payloadBytes.first,
                        filename = uploadName,
                        mimeType = uploadMime,
                    )
                    if (uploaded.isImage) hasImages = true
                    if (noteBuilder.isNotEmpty()) noteBuilder.append("\n\n")
                    if (uploaded.isImage) {
                        noteBuilder.append("![${uploaded.filename}](${uploaded.url})")
                    } else {
                        noteBuilder.append("[${uploaded.filename}](${uploaded.url})")
                    }
                }

                val finalType = when {
                    sharedUrl.isNotBlank() -> null
                    sharedUris.isNotEmpty() && !hasImages -> "file"
                    else -> "note"
                }

                TsuyuApi.saveBookmark(
                    serverUrl = serverUrl,
                    apiKey = apiKey,
                    url = sharedUrl,
                    title = title,
                    note = noteBuilder.toString(),
                    collectionId = selectedColId,
                    favorite = favorite,
                    type = finalType,
                )

                runOnUiThread {
                    Toast.makeText(this, "Guardado en tsuyu", Toast.LENGTH_SHORT).show()
                    finish()
                }
            } catch (e: Exception) {
                runOnUiThread {
                    btnShareSave.isEnabled = true
                    tvShareMsg.setTextColor(getColor(R.color.danger))
                    tvShareMsg.text = "Error: ${e.message ?: e.javaClass.simpleName}"
                }
            }
        }
    }

    private fun queryDisplayName(uri: Uri): String {
        try {
            contentResolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME), null, null, null)?.use { cursor ->
                if (cursor.moveToFirst()) {
                    val idx = cursor.getColumnIndex(OpenableColumns.DISPLAY_NAME)
                    if (idx >= 0) {
                        val name = cursor.getString(idx)
                        if (!name.isNullOrBlank()) return name
                    }
                }
            }
        } catch (_: Exception) {
        }
        return uri.lastPathSegment?.substringAfterLast('/')?.ifBlank { "adjunto" } ?: "adjunto"
    }

    private fun queryFileSize(uri: Uri): Long {
        try {
            contentResolver.query(uri, arrayOf(OpenableColumns.SIZE), null, null, null)?.use { cursor ->
                if (cursor.moveToFirst()) {
                    val idx = cursor.getColumnIndex(OpenableColumns.SIZE)
                    if (idx >= 0 && !cursor.isNull(idx)) return cursor.getLong(idx)
                }
            }
        } catch (_: Exception) {
        }
        return -1L
    }

    private fun readBytesBounded(uri: Uri, maxBytes: Int): ByteArray {
        val reported = queryFileSize(uri)
        if (reported > maxBytes) {
            throw IllegalArgumentException("El archivo supera el límite permitido (${maxBytes / (1024 * 1024)} MB)")
        }
        val out = ByteArrayOutputStream()
        val buf = ByteArray(16 * 1024)
        var total = 0
        contentResolver.openInputStream(uri)?.use { stream ->
            while (true) {
                val n = stream.read(buf)
                if (n <= 0) break
                total += n
                if (total > maxBytes) {
                    throw IllegalArgumentException("El archivo supera el límite permitido (${maxBytes / (1024 * 1024)} MB)")
                }
                out.write(buf, 0, n)
            }
        } ?: throw IllegalStateException("No se pudo leer el archivo compartido")
        return out.toByteArray()
    }

    /**
     * Reads URI bytes safely with bounded memory. Images up to 24 MB are read and downscaled
     * to <= 1920px JPEG when > 5 MB so they fit within Tsuyu's 8 MB attachment limit.
     * Non-image files are capped strictly at 8 MB before hitting heap.
     */
    private fun readUriBytesWithImageResize(uri: Uri, mime: String): Pair<ByteArray, Boolean> {
        val isResizableImage = mime.startsWith("image/") && mime != "image/gif"
        val readCap = if (isResizableImage) 24 * 1024 * 1024 else 8 * 1024 * 1024
        val raw = readBytesBounded(uri, readCap)

        val softLimit = 5 * 1024 * 1024
        if (raw.size <= softLimit || !isResizableImage) {
            return raw to false
        }

        val bmp = BitmapFactory.decodeByteArray(raw, 0, raw.size) ?: return raw to false
        val maxDim = 1920
        val scale = minOf(1f, maxDim.toFloat() / maxOf(bmp.width, bmp.height).toFloat())
        val target = if (scale < 1f) {
            Bitmap.createScaledBitmap(
                bmp,
                (bmp.width * scale).toInt().coerceAtLeast(1),
                (bmp.height * scale).toInt().coerceAtLeast(1),
                true,
            )
        } else {
            bmp
        }
        val out = ByteArrayOutputStream()
        target.compress(Bitmap.CompressFormat.JPEG, 84, out)
        if (target !== bmp) target.recycle()
        bmp.recycle()
        return out.toByteArray() to true
    }

    override fun onDestroy() {
        super.onDestroy()
        executor.shutdown()
    }
}
