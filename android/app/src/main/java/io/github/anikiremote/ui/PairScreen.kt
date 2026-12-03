package io.github.anikiremote.ui

import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Computer
import androidx.compose.material3.Button
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import io.github.anikiremote.Discovery
import io.github.anikiremote.FoundPc
import io.github.anikiremote.LineConnection
import io.github.anikiremote.Prefs
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import org.json.JSONObject

@Composable
fun PairScreen(onPaired: () -> Unit) {
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    var scanning by remember { mutableStateOf(false) }
    var found by remember { mutableStateOf<List<FoundPc>>(emptyList()) }
    var manualIp by remember { mutableStateOf("") }
    var target by remember { mutableStateOf<FoundPc?>(null) }
    var connection by remember { mutableStateOf<LineConnection?>(null) }
    var code by remember { mutableStateOf("") }
    var busy by remember { mutableStateOf(false) }
    var error by remember { mutableStateOf<String?>(null) }

    fun scan() {
        if (scanning) return
        scanning = true
        error = null
        scope.launch {
            val result = withContext(Dispatchers.IO) { Discovery.scan(context) }
            found = result
            scanning = false
        }
    }

    fun begin(pc: FoundPc) {
        busy = true
        error = null
        scope.launch {
            val c = withContext(Dispatchers.IO) {
                runCatching {
                    val conn = LineConnection(pc.host, pc.port, readTimeoutMs = 8000)
                    conn.send(JSONObject().put("t", "pairStart").put("device", Prefs.deviceName))
                    if (conn.await("pairStart") == null) {
                        conn.close()
                        null
                    } else conn
                }.getOrNull()
            }
            busy = false
            if (c == null) {
                error = "Couldn't reach ${pc.name}. Is Playnite running with Aniki Helper, on the same Wi-Fi?"
            } else {
                connection?.close()
                connection = c
                target = pc
                code = ""
            }
        }
    }

    fun submit() {
        val c = connection ?: return
        val pc = target ?: return
        if (code.length != 4) return
        busy = true
        error = null
        scope.launch {
            val reply = withContext(Dispatchers.IO) {
                runCatching {
                    c.send(JSONObject().put("t", "pair").put("code", code).put("device", Prefs.deviceName))
                    c.await("paired")
                }.getOrNull()
            }
            busy = false
            if (reply != null && reply.optBoolean("ok")) {
                Prefs.savePairing(
                    context,
                    pc.host,
                    pc.port,
                    reply.optString("token"),
                    reply.optString("name", pc.name),
                    reply.optString("mac", "")
                )
                withContext(Dispatchers.IO) { c.close() }
                connection = null
                onPaired()
            } else {
                error = if (reply == null) "No answer from the PC. Try again." else "That code didn't match. Check the TV and try again."
                code = ""
            }
        }
    }

    LaunchedEffect(Unit) { scan() }
    DisposableEffect(Unit) {
        onDispose { connection?.let { c -> Thread { c.close() }.start() } }
    }

    Column(
        Modifier
            .fillMaxSize()
            .background(Bg)
            .verticalScroll(rememberScrollState())
            .padding(24.dp),
        horizontalAlignment = Alignment.CenterHorizontally
    ) {
        Spacer(Modifier.height(32.dp))
        Text("Aniki Remote", fontSize = 30.sp, fontWeight = FontWeight.Bold)
        Spacer(Modifier.height(8.dp))

        if (target == null) {
            Text(
                "Pick your PC. Playnite needs to be running with Aniki Helper, on the same Wi-Fi as this phone.",
                color = TextDim,
                textAlign = TextAlign.Center
            )
            Spacer(Modifier.height(24.dp))

            if (scanning && found.isEmpty()) {
                CircularProgressIndicator()
                Spacer(Modifier.height(12.dp))
                Text("Looking for PCs...", color = TextDim)
            }

            found.forEach { pc ->
                Row(
                    Modifier
                        .fillMaxWidth()
                        .padding(vertical = 6.dp)
                        .background(Surface2, RoundedCornerShape(16.dp))
                        .clickable(enabled = !busy) { begin(pc) }
                        .padding(16.dp),
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    Icon(Icons.Filled.Computer, contentDescription = null, tint = Accent, modifier = Modifier.size(32.dp))
                    Spacer(Modifier.width(16.dp))
                    Column {
                        Text(pc.name, fontWeight = FontWeight.SemiBold, fontSize = 18.sp)
                        Text(pc.host, color = TextDim, fontSize = 14.sp)
                    }
                }
            }

            if (!scanning) {
                if (found.isEmpty()) {
                    Text("No PCs found.", color = TextDim)
                }
                TextButton(onClick = { scan() }) { Text("Search again") }
            }

            Spacer(Modifier.height(24.dp))
            Text("Or type the PC's IP address", color = TextDim)
            Spacer(Modifier.height(8.dp))
            Row(verticalAlignment = Alignment.CenterVertically) {
                OutlinedTextField(
                    value = manualIp,
                    onValueChange = { manualIp = it.trim() },
                    singleLine = true,
                    placeholder = { Text("192.168.1.20") },
                    keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Uri, imeAction = ImeAction.Go),
                    keyboardActions = KeyboardActions(onGo = {
                        if (manualIp.isNotEmpty()) begin(FoundPc(manualIp, manualIp, Prefs.DEFAULT_PORT))
                    }),
                    modifier = Modifier.weight(1f)
                )
                Spacer(Modifier.width(8.dp))
                Button(
                    onClick = { begin(FoundPc(manualIp, manualIp, Prefs.DEFAULT_PORT)) },
                    enabled = manualIp.isNotEmpty() && !busy
                ) { Text("Connect") }
            }
        } else {
            Text(
                "A code is showing on your TV. Enter it here.",
                color = TextDim,
                textAlign = TextAlign.Center
            )
            Spacer(Modifier.height(24.dp))
            OutlinedTextField(
                value = code,
                onValueChange = { v ->
                    code = v.filter { it.isDigit() }.take(4)
                    if (code.length == 4) submit()
                },
                singleLine = true,
                textStyle = MaterialTheme.typography.headlineMedium.copy(textAlign = TextAlign.Center),
                keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.NumberPassword, imeAction = ImeAction.Done),
                keyboardActions = KeyboardActions(onDone = { submit() }),
                modifier = Modifier.width(200.dp)
            )
            Spacer(Modifier.height(16.dp))
            Row(horizontalArrangement = Arrangement.spacedBy(12.dp)) {
                OutlinedButton(onClick = {
                    connection?.let { c -> Thread { c.close() }.start() }
                    connection = null
                    target = null
                }) { Text("Back") }
                Button(onClick = { submit() }, enabled = code.length == 4 && !busy) { Text("Pair") }
            }
        }

        if (busy) {
            Spacer(Modifier.height(16.dp))
            CircularProgressIndicator()
        }

        error?.let {
            Spacer(Modifier.height(16.dp))
            Text(it, color = AccentPink, textAlign = TextAlign.Center)
        }
    }
}
