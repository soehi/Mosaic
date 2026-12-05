package app.mosaic.tasks.ui.account

import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import app.mosaic.tasks.AccountCache
import app.mosaic.tasks.AppContainer
import app.mosaic.tasks.R
import app.mosaic.tasks.core.auth.SessionIdentity
import app.mosaic.tasks.core.auth.SessionState
import app.mosaic.tasks.core.data.db.SyncStateEntity
import app.mosaic.tasks.core.wire.AccountDto
import app.mosaic.tasks.ui.ErrorMessages
import app.mosaic.tasks.ui.UiMessage
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharingStarted
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.stateIn
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch

data class AccountUiState(
    val checking: Boolean = false,
    val account: AccountDto? = null,
    val message: UiMessage? = null,
    val messageIsError: Boolean = false,
)

class AccountViewModel(
    private val container: AppContainer,
    private val cache: AccountCache,
) : ViewModel() {
    val sessionState: StateFlow<SessionState> = container.session.state
    val identity: SessionIdentity? get() = container.session.identity

    val syncState: StateFlow<SyncStateEntity?> = cache.repository.observeSyncState()
        .stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), null)

    private val _ui = MutableStateFlow(AccountUiState())
    val ui: StateFlow<AccountUiState> = _ui

    fun verify() {
        if (_ui.value.checking) return
        _ui.update { it.copy(checking = true, message = null) }
        viewModelScope.launch {
            try {
                val account = container.session.me(cache.account)
                _ui.update {
                    it.copy(
                        checking = false,
                        account = account,
                        message = UiMessage.code(R.string.account_verified),
                        messageIsError = false,
                    )
                }
            } catch (e: CancellationException) {
                throw e
            } catch (e: Throwable) {
                _ui.update {
                    it.copy(
                        checking = false,
                        message = ErrorMessages.of(e),
                        messageIsError = true,
                    )
                }
            }
        }
    }

    fun signOut() {
        viewModelScope.launch {
            container.session.signOut(cache.account)
        }
    }
}
