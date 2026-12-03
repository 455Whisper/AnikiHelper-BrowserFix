package io.github.anikiremote

import android.content.Context
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import java.io.File

/**
 * What the app keeps on the phone so the library works offline: the last library list,
 * covers, backgrounds and game details. Kept in the app's own files (not the cache), so
 * Android doesn't throw it away; refreshed whenever the PC is connected.
 *
 * Images are saved as <game id>_<stamp>.jpg. The stamp is the image's file name in Playnite,
 * which changes whenever the picture changes, so a new stamp means "download it again".
 */
object Store {
    private fun dir(context: Context, name: String) = File(context.filesDir, name).apply { mkdirs() }

    private fun safe(stamp: String) = stamp.replace(Regex("[^A-Za-z0-9._-]"), "_").take(80)

    // ---- library list ----

    fun saveLibrary(context: Context, json: String) {
        runCatching { File(context.filesDir, "library.json").writeText(json) }
    }

    fun loadLibrary(context: Context): String? =
        runCatching { File(context.filesDir, "library.json").takeIf { it.exists() }?.readText() }.getOrNull()

    // ---- details ----

    fun saveDetails(context: Context, id: String, json: String) {
        runCatching { File(dir(context, "details"), "$id.json").writeText(json) }
    }

    fun loadDetails(context: Context, id: String): String? =
        runCatching { File(dir(context, "details"), "$id.json").takeIf { it.exists() }?.readText() }.getOrNull()

    // ---- images ("covers" / "backgrounds") ----

    fun imageFile(context: Context, folder: String, id: String, stamp: String) =
        File(dir(context, folder), "${id}_${safe(stamp)}.jpg")

    /** Any saved picture for this game, whatever its stamp (for offline use). */
    fun anyImage(context: Context, folder: String, id: String): File? =
        dir(context, folder).listFiles { f -> f.name.startsWith("${id}_") }?.maxByOrNull { it.lastModified() }

    fun saveImage(context: Context, folder: String, id: String, stamp: String, bitmap: Bitmap) {
        runCatching {
            val file = imageFile(context, folder, id, stamp)
            file.outputStream().use { bitmap.compress(Bitmap.CompressFormat.JPEG, 88, it) }
            // Older versions of this game's picture.
            dir(context, folder).listFiles { f -> f.name.startsWith("${id}_") && f != file }?.forEach { it.delete() }
        }
    }

    fun decode(file: File?): Bitmap? =
        if (file == null || !file.exists()) null else runCatching { BitmapFactory.decodeFile(file.absolutePath) }.getOrNull()

    /** Forget everything saved for one game (it was removed from the library). */
    fun removeGame(context: Context, id: String) {
        File(dir(context, "details"), "$id.json").delete()
        listOf("covers", "backgrounds").forEach { folder ->
            dir(context, folder).listFiles { f -> f.name.startsWith("${id}_") }?.forEach { it.delete() }
        }
    }

    /** Space used by saved covers, backgrounds and details, in bytes. */
    fun size(context: Context): Long =
        listOf("covers", "backgrounds", "details").sumOf { name ->
            dir(context, name).listFiles()?.sumOf { it.length() } ?: 0L
        }

    fun clear(context: Context) {
        listOf("covers", "backgrounds", "details").forEach { name ->
            dir(context, name).listFiles()?.forEach { it.delete() }
        }
        File(context.filesDir, "library.json").delete()
    }
}
