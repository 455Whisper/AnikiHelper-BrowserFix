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
import androidx.activity.compose.BackHandler
import androidx.activity.compose.setContent
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.padding
import androidx.compose.material3.Scaffold
import androidx.compose.runtime.Composable
import androidx.compose.foundation.lazy.grid.rememberLazyGridState
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.LocalLifecycleOwner
import androidx.lifecycle.repeatOnLifecycle
import io.github.anikiremote.ui.AnikiTheme
import io.github.anikiremote.ui.Bg
import io.github.anikiremote.ui.ControllerScreen
import io.github.anikiremote.ui.EditScreen
import io.github.anikiremote.ui.GameScreen
import io.github.anikiremote.ui.ImagePickerScreen
import io.github.anikiremote.ui.LibraryScreen
import io.github.anikiremote.ui.PairScreen
import io.github.anikiremote.ui.SettingsScreen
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

/** The controller is home; the library and settings open from its top bar (EXTRA_TAB 2 / 3 open them directly). */
private enum class Page { Controller, Library, Settings, Game, Edit, Picker }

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

    var page by rememberSaveable { mutableStateOf(Page.Controller) }
    var gameId by rememberSaveable { mutableStateOf("") }
    var pickKind by rememberSaveable { mutableStateOf("cover") }
    // The library's filter, search and scroll live here so they survive visiting a game.
    val libraryFilter = rememberSaveable { mutableStateOf<String?>(null) }
    val librarySearch = rememberSaveable { mutableStateOf("") }
    val libraryGrid = rememberLazyGridState()
    LaunchedEffect(requestedTab.intValue) {
        when (requestedTab.intValue) {
            -1 -> return@LaunchedEffect
            2 -> page = Page.Library
            3 -> page = Page.Settings
            else -> page = Page.Controller
        }
        requestedTab.intValue = -1
    }
    fun back() {
        page = when (page) {
            Page.Picker -> Page.Edit
            Page.Edit -> Page.Game
            Page.Game -> Page.Library
            else -> Page.Controller
        }
    }
    BackHandler(enabled = page != Page.Controller) { back() }

    Scaffold(containerColor = Bg) { padding ->
        Box(Modifier.fillMaxSize().padding(padding)) {
            when (page) {
                Page.Controller -> ControllerScreen(
                    state,
                    onLibrary = { page = Page.Library },
                    onSettings = { page = Page.Settings }
                )
                Page.Library -> LibraryScreen(
                    state,
                    onBack = { page = Page.Controller },
                    onOpen = {
                        gameId = it
                        page = Page.Game
                    },
                    selectedFilter = libraryFilter,
                    searchText = librarySearch,
                    gridState = libraryGrid
                )
                Page.Game -> GameScreen(gameId, state, onBack = { back() }, onEdit = { page = Page.Edit }, onRemoved = { page = Page.Library })
                Page.Edit -> EditScreen(gameId, state, onBack = { back() }, onPick = {
                    pickKind = it
                    page = Page.Picker
                })
                Page.Picker -> {
                    val name = Remote.savedDetails(gameId)?.name
                        ?: Remote.library.value?.firstOrNull { it.id == gameId }?.name ?: ""
                    ImagePickerScreen(gameId, pickKind, name, onDone = { back() })
                }
                Page.Settings -> SettingsScreen(
                    state,
                    onBack = { page = Page.Controller },
                    onForget = {
                        LiveService.stop(context)
                        Prefs.forget(context)
                        Remote.restart(context)
                        paired = false
                    }
                )
            }
        }
    }
}
