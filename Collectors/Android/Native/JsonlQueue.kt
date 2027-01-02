package dev.orisumi

import android.content.Context
import java.io.File
import java.io.FileOutputStream
import java.io.RandomAccessFile
import java.nio.file.Files
import java.nio.file.StandardCopyOption
import org.json.JSONObject

/** One instance per queue in the app process, shared by the producer and capture worker. */
internal class JsonlQueue(private val file: File, private val reserve: (Int) -> Long) {
    constructor(context: Context, name: String) : this(context.filesDir.resolve("$name-queue.jsonl"), { count ->
        val prefs = context.getSharedPreferences(name, Context.MODE_PRIVATE)
        val last = prefs.getLong("last_id", 0)
        // Reserve before appending. A crash may skip an ID but must never reuse one already committed.
        check(prefs.edit().putLong("last_id", last + count).commit())
        last
    })

    // A process killed in append can leave an incomplete final line. Never concatenate it with the next row.
    private fun trimTail() {
        if (!file.exists()) return
        RandomAccessFile(file, "rw").use { data ->
            var end = data.length()
            while (end > 0) {
                data.seek(end - 1)
                if (data.read() == 10) break
                end--
            }
            if (end < data.length()) data.setLength(end)
        }
    }

    fun append(row: JSONObject) = append(listOf(row))

    @Synchronized fun append(rows: List<JSONObject>) {
        var id = reserve(rows.size)
        for (row in rows) row.put("id", ++id)
        trimTail()
        FileOutputStream(file, true).use { write(it, rows) }
    }

    private fun write(output: FileOutputStream, rows: List<JSONObject>) {
        for (row in rows) output.write("$row\n".toByteArray())
        output.fd.sync()
    }

    @Synchronized fun read(): List<JSONObject> {
        if (!file.exists()) return emptyList()
        trimTail()
        return file.useLines { lines -> lines.map(::JSONObject).toList() }
    }

    @Synchronized fun confirm(id: Long) {
        if (id == 0L) return
        val remaining = read().filter { it.getLong("id") > id }
        val temp = File(file.parentFile, "${file.name}.tmp")
        FileOutputStream(temp).use { write(it, remaining) }
        Files.move(temp.toPath(), file.toPath(), StandardCopyOption.ATOMIC_MOVE, StandardCopyOption.REPLACE_EXISTING)
    }
}
