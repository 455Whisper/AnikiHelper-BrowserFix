package io.github.anikiremote

import android.Manifest
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Build
import android.os.Bundle
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.runtime.MutableIntState
import androidx.core.content.ContextCompat
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.padding
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Gamepad
import androidx.compose.material.icons.filled.GridView
import androidx.compose.material.icons.filled.Mouse
import androidx.compose.material.icons.filled.Settings
import androidx.compose.material3.Icon
import androidx.compose.material3.NavigationBar
import androidx.compose.material3.NavigationBarItem
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.LocalLifecycleOwner
import androidx.lifecycle.repeatOnLifecycle
import io.github.anikiremote.ui.AnikiTheme
import io.github.anikiremote.ui.Bg
import io.github.anikiremote.ui.LibraryScreen
import io.github.anikiremote.ui.PairScreen
import io.github.anikiremote.ui.RemoteScreen
import io.github.anikiremote.ui.SettingsScreen
import io.github.anikiremote.ui.TouchpadScreen
import kotlinx.coroutines.delay

class MainActivity : ComponentActivity() {
    private val requestedTab = mutableIntStateOf(-1)

    private val notificationPermission =
        registerForActivityResult(ActivityResultContracts.RequestPermission()) { }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        requestedTab.intValue = intent?.getIntExtra(EXTRA_TAB, -1) ?: -1
        setContent {
            AnikiTheme {
                AppRoot(requestedTab)
            }
        }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        val tab = intent.getIntExtra(EXTRA_TAB, -1)
        if (tab >= 0) requestedTab.intValue = tab
    }

    override fun onStart() {
        super.onStart()
        Remote.acquire(this, "ui")
        LiveService.startIfWanted(this)
        // The live widget's (quiet) notification needs this on Android 13+. Ask once.
        if (Build.VERSION.SDK_INT >= 33 && Prefs.isPaired(this) && !Prefs.askedNotifications(this) &&
            ContextCompat.checkSelfPermission(this, Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED
        ) {
            Prefs.setAskedNotifications(this)
            notificationPermission.launch(Manifest.permission.POST_NOTIFICATIONS)
        }
    }

    override fun onStop() {
        super.onStop()
        Remote.release("ui")
    }

    companion object {
        const val EXTRA_TAB = "tab"
    }
}

private data class Tab(val label: String, val icon: ImageVector)

private val tabs = listOf(
    Tab("Remote", Icons.Filled.Gamepad),
    Tab("Touchpad", Icons.Filled.Mouse),
    Tab("Library", Icons.Filled.GridView),
    Tab("Settings", Icons.Filled.Settings)
)

@Composable
private fun AppRoot(requestedTab: MutableIntState) {
    val context = androidx.compose.ui.platform.LocalContext.current
    var paired by remember { mutableStateOf(Prefs.isPaired(context)) }
    val state by Remote.state.collectAsState()

    // The PC forgot this phone (or its paired list was reset): pair again.
    LaunchedEffect(state, paired) {
        if (paired && state == ConnState.Unpaired && Prefs.isPaired(context)) {
            Prefs.forget(context)
            paired = false
        }
    }

    if (!paired) {
        PairScreen(onPaired = {
            Remote.restart(context)
            LiveService.startIfWanted(context)
            paired = true
        })
        return
    }

    // Poll the PC's status while the app is in front.
    val lifecycle = LocalLifecycleOwner.current.lifecycle
    LaunchedEffect(lifecycle) {
        lifecycle.repeatOnLifecycle(Lifecycle.State.RESUMED) {
            while (true) {
                if (Remote.state.value == ConnState.Connected) Remote.requestStatus()
                delay(2500)
            }
        }
    }

    var tab by rememberSaveable { mutableIntStateOf(0) }
    LaunchedEffect(requestedTab.intValue) {
        val wanted = requestedTab.intValue
        if (wanted in tabs.indices) {
            tab = wanted
            requestedTab.intValue = -1
        }
    }
    Scaffold(
        containerColor = Bg,
        bottomBar = {
            NavigationBar {
                tabs.forEachIndexed { i, t ->
                    NavigationBarItem(
                        selected = tab == i,
                        onClick = { tab = i },
                        icon = { Icon(t.icon, contentDescription = t.label) },
                        label = { Text(t.label) }
                    )
                }
            }
        }
    ) { padding ->
        Box(Modifier.fillMaxSize().padding(padding)) {
            when (tab) {
                0 -> RemoteScreen(state)
                1 -> TouchpadScreen(state)
                2 -> LibraryScreen(state)
                else -> SettingsScreen(state, onForget = {
                    LiveService.stop(context)
                    Prefs.forget(context)
                    Remote.restart(context)
                    paired = false
                })
            }
        }
    }
}
