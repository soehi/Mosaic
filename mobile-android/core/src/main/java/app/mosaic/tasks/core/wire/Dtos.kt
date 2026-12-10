package app.mosaic.tasks.core.wire

import kotlinx.serialization.SerialName
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.JsonElement

// ---------------------------------------------------------------------------
// 认证 / 会话（对齐 server/src/Mosaic.Server/Auth/AuthEndpoints.cs）
// ---------------------------------------------------------------------------

@Serializable
data class LoginRequest(
    val email: String,
    val password: String,
    val deviceLabel: String,
    val platform: String,
)

@Serializable
data class RegisterRequest(
    val email: String,
    val password: String,
    val code: String,
    val deviceLabel: String,
    val platform: String,
)

@Serializable
data class EmailCodeRequest(
    val email: String,
    val purpose: String,
)

@Serializable
data class ForgotPasswordRequest(val email: String)

@Serializable
data class ResetPasswordRequest(
    val email: String,
    val code: String,
    val newPassword: String,
)

@Serializable
data class RefreshRequest(val refreshToken: String)

@Serializable
data class LogoutRequest(
    val refreshToken: String,
    @SerialName("allDevices") val allDevices: Boolean = false,
)

@Serializable
data class StatusResponse(
    val status: String = "",
    val resendAfterSeconds: Int? = null,
)

@Serializable
data class AuthPolicyDto(
    val requireEmailVerification: Boolean = true,
    val emailAvailable: Boolean = false,
    val codeLength: Int = 6,
    val codeTtlSeconds: Int = 0,
    val resendAfterSeconds: Int = 60,
    val passwordMinLength: Int = 8,
    val passwordMaxLength: Int = 200,
)

@Serializable
data class UserDto(
    val id: String = "",
    val email: String = "",
    val createdAt: String? = null,
    val emailVerifiedAt: String? = null,
)

@Serializable
data class AccountDto(
    val userId: String = "",
    val email: String = "",
    val displayName: String? = null,
    val createdAt: String? = null,
    val emailVerifiedAt: String? = null,
    val user: UserDto? = null,
)

@Serializable
data class SessionDto(
    val accessToken: String = "",
    val refreshToken: String = "",
    val accessTokenExpiresAt: String? = null,
    val refreshTokenExpiresAt: String? = null,
    val expiresIn: Long = 0,
    val user: UserDto? = null,
    val account: AccountDto? = null,
)

// ---------------------------------------------------------------------------
// 配对（对齐 Auth/MobilePairingEndpoints.cs；reference 43 位、确认码 6 位、300 秒）
// ---------------------------------------------------------------------------

@Serializable
data class PairingClaimRequest(
    val reference: String,
    val deviceLabel: String,
    val appVersion: String,
)

@Serializable
data class PairingClaimDto(
    val deviceCode: String = "",
    val shortCode: String = "",
    val expiresIn: Long = 0,
    val interval: Int = 5,
)

@Serializable
data class PairingPollRequest(val deviceCode: String)

@Serializable
data class PairingPollDto(
    val status: String = "",
    val interval: Int = 5,
    val session: SessionDto? = null,
)

// ---------------------------------------------------------------------------
// 同步 v2（对齐 server/src/Mosaic.Server/Sync/*）
// ---------------------------------------------------------------------------

@Serializable
data class SyncCapabilitiesDto(
    val protocol: Int = 0,
    val minClientProtocol: Int = 0,
    val epoch: String = "",
    val migrationState: String = "",
    val migrationStateDetail: String? = null,
    val features: List<String> = emptyList(),
    val legacyWritesAccepted: Boolean = false,
    val serverVersion: String = "",
)

@Serializable
data class AttachmentRefDto(
    val id: String = "",
    val taskId: String? = null,
    val fileName: String = "",
    val sizeBytes: Long = 0,
    val sha256: String = "",
    val addedAtUtc: String? = null,
    val serverRevision: Long = 0,
    val deleted: Boolean = false,
)

/**
 * `PUT /v1/attachments/{id}` 与 `GET /v1/attachments/{id}`（JSON 侧）的响应项：
 * `{ id, taskId, fileName, sizeBytes, sha256, createdAt, updatedAt, duplicate }`。
 */
@Serializable
data class AttachmentDto(
    val id: String = "",
    val taskId: String? = null,
    val fileName: String = "",
    val sizeBytes: Long = 0,
    val sha256: String = "",
    val createdAt: String? = null,
    val updatedAt: String? = null,
    val duplicate: Boolean = false,
)

/**
 * `GET /v1/attachments` 清单：`{ items, usageBytes, quotaBytes, maxBytes }`。
 * `maxBytes` 是单文件上限，`quotaBytes` 是账号总配额，`usageBytes` 是当前占用。
 */
@Serializable
data class AttachmentManifestDto(
    val items: List<AttachmentDto> = emptyList(),
    val usageBytes: Long = 0,
    val quotaBytes: Long = 0,
    val maxBytes: Long = 0,
)

/**
 * 任务 payload。字段集合冻结自 `V2Validation.TaskPayload`：
 * `id/title/notes/isCompleted/createdAtUtc/updatedAtUtc/revision/
 * completedAtUtc/archivedAtUtc/restoredAtUtc/attachments`。
 * 用宽松默认值解码，缺失字段由调用方按“跳过该条”处理。
 */
@Serializable
data class TaskPayloadDto(
    val id: String? = null,
    val title: String = "",
    val notes: String = "",
    val isCompleted: Boolean = false,
    val createdAtUtc: String? = null,
    val updatedAtUtc: String? = null,
    val revision: Long = 0,
    val completedAtUtc: String? = null,
    val archivedAtUtc: String? = null,
    val restoredAtUtc: String? = null,
    val attachments: List<AttachmentRefDto> = emptyList(),
    val attachmentCount: Int? = null,
    val hasAttachments: Boolean? = null,
)

@Serializable
data class SnapshotRequest(val deviceId: String)

@Serializable
data class SnapshotItemDto(
    val kind: String = "",
    val key: String = "",
    val serverRevision: Long = 0,
    val revision: Long = 0,
    val deleted: Boolean = false,
    val payload: JsonElement? = null,
    val attachments: List<AttachmentRefDto> = emptyList(),
)

@Serializable
data class SnapshotDto(
    val protocol: Int = 0,
    val format: String = "",
    val snapshotId: String = "",
    val sequence: Long = 0,
    val epoch: String = "",
    val floor: String = "0",
    val cursor: String = "0",
    val startCursor: String = "0",
    val selfContained: Boolean = false,
    val createdAt: String? = null,
    val contentSha256: String = "",
    val items: List<SnapshotItemDto> = emptyList(),
    val pendingConflictCount: Int = 0,
)

@Serializable
data class SyncChangeDto(
    val cursor: String = "0",
    val serverRevision: Long = 0,
    val kind: String = "",
    val key: String = "",
    val deleted: Boolean = false,
    val payload: JsonElement? = null,
    val deviceId: String? = null,
    val createdAt: String? = null,
    val originOperationId: String? = null,
    val epoch: String? = null,
)

@Serializable
data class SyncPageDto(
    val protocol: Int = 0,
    val epoch: String = "",
    val snapshotId: String? = null,
    val changes: List<SyncChangeDto> = emptyList(),
    val nextCursor: String = "0",
    val hasMore: Boolean = false,
    val floor: String = "0",
)

/**
 * `GET /v1/sync/items/{kind}/{key}`：`{ item, epoch }`。
 * `item` 与服务端 `V2Contracts.CurrentItemDto` 同形（kind/key/serverRevision/deleted/
 * payload/attachments），因此复用 [ReceiptItemDto]；响应不带 `revision`，解码为默认 0。
 * 从未存在的项由服务端返回 404 `sync.item_not_found`；墓碑项以 `deleted=true` 返回。
 */
@Serializable
data class ItemLookupDto(
    val item: ReceiptItemDto? = null,
    val epoch: String = "",
)

// ---------------------------------------------------------------------------
// 客户端更新（对齐 server/src/Mosaic.Server/Updates/UpdateEndpoints.cs）
// ---------------------------------------------------------------------------

/**
 * `GET /v1/updates/latest`（无认证）：`{ desktop: { version }, android: { version, versionCode } }`。
 * `android.versionCode` 缺失时保持为 null，由客户端回退到 versionName 语义比较。
 */
@Serializable
data class UpdateLatestDto(
    val desktop: DesktopReleaseDto? = null,
    val android: AndroidReleaseDto? = null,
)

@Serializable
data class DesktopReleaseDto(val version: String = "")

@Serializable
data class AndroidReleaseDto(
    val version: String = "",
    val versionCode: Int? = null,
)

// ---------------------------------------------------------------------------
// 错误包裹（对齐 Http/ApiPipeline.WriteErrorAsync）
// ---------------------------------------------------------------------------

@Serializable
data class ApiErrorDto(
    val code: String = "",
    val message: String? = null,
    val traceId: String? = null,
    val details: JsonElement? = null,
)

// ---------------------------------------------------------------------------
// v2 写命令（对齐 Sync/V2Contracts.cs、V2Validation.cs、V2CommandExecutor.cs）
// ---------------------------------------------------------------------------

/** `POST /v1/sync/changes` 的回执；`change` 是命令应用后的当前条目。 */
@Serializable
data class ReceiptItemDto(
    val kind: String = "",
    val key: String = "",
    val serverRevision: Long = 0,
    val revision: Long = 0,
    val deleted: Boolean = false,
    val payload: JsonElement? = null,
    val attachments: List<AttachmentRefDto> = emptyList(),
)

@Serializable
data class SyncReceiptDto(
    val operationId: String = "",
    val requestSha256: String = "",
    val outcome: String = "",
    val serverRevision: Long = 0,
    val cursor: String = "0",
    val ackCursor: String = "0",
    val change: ReceiptItemDto? = null,
    val changes: List<SyncChangeDto> = emptyList(),
    val replayed: Boolean = false,
)

/** 409 `sync.conflict` 的 details：服务端当前版本。 */
@Serializable
data class SyncConflictDetailsDto(
    val protocol: Int = 0,
    val operationId: String = "",
    val requestSha256: String = "",
    val baseServerRevision: Long = 0,
    val current: ReceiptItemDto? = null,
)
