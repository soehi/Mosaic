package app.mosaic.tasks

import android.content.Context
import android.content.Intent
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import app.mosaic.tasks.core.config.PairingDeepLink
import app.mosaic.tasks.core.config.PairingLink
import app.mosaic.tasks.prefs.AppPreferences
import app.mosaic.tasks.ui.MosaicApp
import kotlinx.coroutines.flow.MutableStateFlow

class MainActivity : ComponentActivity() {
    private val pendingPairing = MutableStateFlow<PairingLink?>(null)

    override fun attachBaseContext(newBase: Context) {
        val language = AppPreferences(newBase).state.value.language
        super.attachBaseContext(LocaleHelper.wrap(newBase, language))
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        val container = (application as MosaicApplication).container
        setContent {
            MosaicApp(container = container, pendingPairing = pendingPairing)
        }
        handleDeepLink(intent)
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        handleDeepLink(intent)
    }

    /** 只接受 `/device/mobile/connect#<43>` 与 `mosaic://pair?reference=<43>`，其余忽略。 */
    private fun handleDeepLink(intent: Intent?) {
        if (intent?.action != Intent.ACTION_VIEW) return
        val link = PairingDeepLink.parseLink(intent.dataString) ?: return
        pendingPairing.value = link
    }
}
