package app.mosaic.tasks.ui

import androidx.lifecycle.ViewModel
import androidx.lifecycle.ViewModelProvider
import app.mosaic.tasks.AccountCache
import app.mosaic.tasks.AppContainer
import app.mosaic.tasks.ui.account.AccountViewModel
import app.mosaic.tasks.ui.auth.AuthViewModel
import app.mosaic.tasks.ui.pairing.PairingViewModel
import app.mosaic.tasks.ui.settings.SettingsViewModel
import app.mosaic.tasks.ui.tasks.TaskDetailViewModel
import app.mosaic.tasks.ui.tasks.TasksViewModel

class MosaicViewModelFactory(
    private val container: AppContainer,
    private val cache: AccountCache? = null,
    private val taskKey: String? = null,
) : ViewModelProvider.Factory {
    @Suppress("UNCHECKED_CAST")
    override fun <T : ViewModel> create(modelClass: Class<T>): T = when {
        modelClass.isAssignableFrom(AuthViewModel::class.java) -> AuthViewModel(container) as T
        modelClass.isAssignableFrom(PairingViewModel::class.java) -> PairingViewModel(container) as T
        modelClass.isAssignableFrom(TasksViewModel::class.java) -> TasksViewModel(container, requireNotNull(cache)) as T
        modelClass.isAssignableFrom(TaskDetailViewModel::class.java) ->
            TaskDetailViewModel(container, requireNotNull(cache), requireNotNull(taskKey)) as T

        modelClass.isAssignableFrom(AccountViewModel::class.java) -> AccountViewModel(container, requireNotNull(cache)) as T
        modelClass.isAssignableFrom(SettingsViewModel::class.java) -> SettingsViewModel(container, requireNotNull(cache)) as T
        else -> error("Unknown ViewModel: ${modelClass.name}")
    }
}
