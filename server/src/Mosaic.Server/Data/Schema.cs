namespace Mosaic.Server.Data;

public static class Schema
{
    /// <summary>
    /// Migration 1. Never edit once released: append a new migration instead.
    /// All timestamps are Unix seconds (UTC).
    /// </summary>
    public const string Migration1 = """
        CREATE TABLE IF NOT EXISTS users(
            id TEXT PRIMARY KEY,
            email TEXT NOT NULL UNIQUE COLLATE NOCASE,
            password_salt BLOB NOT NULL,
            password_hash BLOB NOT NULL,
            created_at INTEGER NOT NULL,
            email_verified_at INTEGER NOT NULL);

        CREATE TABLE IF NOT EXISTS sessions(
            id TEXT PRIMARY KEY,
            user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            token_hash TEXT NOT NULL UNIQUE,
            family_id TEXT NOT NULL DEFAULT '',
            created_at INTEGER NOT NULL,
            expires_at INTEGER NOT NULL,
            revoked_at INTEGER,
            device_label TEXT NOT NULL DEFAULT '');
        CREATE INDEX IF NOT EXISTS ix_sessions_user ON sessions(user_id);
        CREATE INDEX IF NOT EXISTS ix_sessions_family ON sessions(family_id);

        CREATE TABLE IF NOT EXISTS refresh_tokens(
            id TEXT PRIMARY KEY,
            user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            token_hash TEXT NOT NULL UNIQUE,
            family_id TEXT NOT NULL,
            created_at INTEGER NOT NULL,
            expires_at INTEGER NOT NULL,
            revoked_at INTEGER,
            replaced_by TEXT,
            device_label TEXT NOT NULL DEFAULT '');
        CREATE INDEX IF NOT EXISTS ix_refresh_family ON refresh_tokens(family_id);
        CREATE INDEX IF NOT EXISTS ix_refresh_user ON refresh_tokens(user_id);

        CREATE TABLE IF NOT EXISTS email_codes(
            id TEXT PRIMARY KEY,
            email_hash TEXT NOT NULL,
            purpose TEXT NOT NULL,
            code_hash TEXT NOT NULL,
            payload_json TEXT NOT NULL DEFAULT '{}',
            expires_at INTEGER NOT NULL,
            attempts INTEGER NOT NULL DEFAULT 0,
            consumed_at INTEGER,
            last_sent_at INTEGER NOT NULL,
            created_at INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS ix_email_codes_lookup
            ON email_codes(email_hash, purpose, consumed_at);
        CREATE INDEX IF NOT EXISTS ix_email_codes_recent
            ON email_codes(email_hash, purpose, created_at);

        CREATE TABLE IF NOT EXISTS device_auth(
            id TEXT PRIMARY KEY,
            user_code_hash TEXT NOT NULL UNIQUE,
            device_code_hash TEXT NOT NULL UNIQUE,
            state TEXT NOT NULL DEFAULT 'pending',
            user_id TEXT REFERENCES users(id) ON DELETE CASCADE,
            session_id TEXT,
            secret_cipher TEXT,
            device_label TEXT NOT NULL DEFAULT '',
            created_at INTEGER NOT NULL,
            expires_at INTEGER NOT NULL,
            approved_at INTEGER,
            consumed_at INTEGER);
        CREATE INDEX IF NOT EXISTS ix_device_auth_state ON device_auth(state, expires_at);
        CREATE INDEX IF NOT EXISTS ix_device_auth_user ON device_auth(user_id);

        CREATE TABLE IF NOT EXISTS backups(
            id TEXT PRIMARY KEY,
            user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            device_id TEXT NOT NULL DEFAULT '',
            base_snapshot_id TEXT,
            content_sha256 TEXT NOT NULL,
            created_at INTEGER NOT NULL,
            size_bytes INTEGER NOT NULL,
            item_count INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS ix_backups_user ON backups(user_id, created_at DESC);

        CREATE TABLE IF NOT EXISTS backup_items(
            id TEXT PRIMARY KEY,
            backup_id TEXT NOT NULL REFERENCES backups(id) ON DELETE CASCADE,
            kind TEXT NOT NULL,
            item_key TEXT NOT NULL,
            payload_json TEXT NOT NULL,
            revision INTEGER NOT NULL DEFAULT 0,
            UNIQUE(backup_id, kind, item_key));

        CREATE TABLE IF NOT EXISTS sync_items(
            user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            kind TEXT NOT NULL,
            item_key TEXT NOT NULL,
            server_revision INTEGER NOT NULL,
            deleted INTEGER NOT NULL DEFAULT 0,
            payload_json TEXT,
            updated_at INTEGER NOT NULL,
            PRIMARY KEY(user_id, kind, item_key));

        CREATE TABLE IF NOT EXISTS sync_counters(
            user_id TEXT PRIMARY KEY REFERENCES users(id) ON DELETE CASCADE,
            revision INTEGER NOT NULL);

        CREATE TABLE IF NOT EXISTS sync_changes(
            seq INTEGER PRIMARY KEY AUTOINCREMENT,
            user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            server_revision INTEGER NOT NULL,
            kind TEXT NOT NULL,
            item_key TEXT NOT NULL,
            deleted INTEGER NOT NULL DEFAULT 0,
            payload_json TEXT,
            device_id TEXT NOT NULL DEFAULT '',
            idempotency_key TEXT,
            created_at INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS ix_sync_changes_user_seq ON sync_changes(user_id, seq);
        CREATE UNIQUE INDEX IF NOT EXISTS ux_sync_changes_idempotency
            ON sync_changes(user_id, idempotency_key) WHERE idempotency_key IS NOT NULL;

        CREATE TABLE IF NOT EXISTS sync_cursors(
            user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            device_id TEXT NOT NULL,
            cursor INTEGER NOT NULL,
            updated_at INTEGER NOT NULL,
            PRIMARY KEY(user_id, device_id));

        CREATE TABLE IF NOT EXISTS settings_audit(
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            user_id TEXT NOT NULL,
            action TEXT NOT NULL,
            created_at INTEGER NOT NULL);

        CREATE TABLE IF NOT EXISTS server_settings(
            key TEXT PRIMARY KEY,
            value TEXT NOT NULL,
            updated_at INTEGER NOT NULL);
        """;

    /// <summary>
    /// Adds per-device session metadata, device authorization details, backup
    /// baseline pointers and the sync history floor used to detect expired cursors.
    /// </summary>
    public const string Migration2 = """
        ALTER TABLE sessions ADD COLUMN platform TEXT NOT NULL DEFAULT '';
        ALTER TABLE sessions ADD COLUMN last_seen_at INTEGER NOT NULL DEFAULT 0;

        ALTER TABLE refresh_tokens ADD COLUMN platform TEXT NOT NULL DEFAULT '';
        ALTER TABLE refresh_tokens ADD COLUMN last_seen_at INTEGER NOT NULL DEFAULT 0;

        ALTER TABLE device_auth ADD COLUMN platform TEXT NOT NULL DEFAULT '';
        ALTER TABLE device_auth ADD COLUMN app_version TEXT NOT NULL DEFAULT '';
        ALTER TABLE device_auth ADD COLUMN last_polled_at INTEGER;

        ALTER TABLE backups ADD COLUMN server_revision INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE backups ADD COLUMN sync_cursor INTEGER NOT NULL DEFAULT 0;

        CREATE TABLE IF NOT EXISTS sync_floor(
            user_id TEXT PRIMARY KEY REFERENCES users(id) ON DELETE CASCADE,
            floor_seq INTEGER NOT NULL,
            updated_at INTEGER NOT NULL);
        """;

    /// <summary>
    /// Migration 3. Task attachment blobs live on disk under
    /// <c>{DataDirectory}/attachments/{userId}/{attachmentId:N}{ext}</c>; this table is the
    /// authoritative manifest. Rows cascade away with the owning user.
    /// </summary>
    public const string Migration3 = """
        CREATE TABLE IF NOT EXISTS attachments(
            id TEXT PRIMARY KEY,
            user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            task_id TEXT NOT NULL,
            file_name TEXT NOT NULL,
            size_bytes INTEGER NOT NULL,
            sha256 TEXT NOT NULL,
            created_at INTEGER NOT NULL,
            updated_at INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS ix_attachments_user ON attachments(user_id, task_id);
        """;

    public const string Migration4 = """
        CREATE TABLE mobile_pairings(
            reference_hash TEXT PRIMARY KEY,
            user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            family_id TEXT NOT NULL,
            expires_at INTEGER NOT NULL,
            device_id TEXT UNIQUE REFERENCES device_auth(id) ON DELETE CASCADE,
            short_code TEXT,
            cancelled_at INTEGER);
        CREATE INDEX ix_mobile_pairings_expires ON mobile_pairings(expires_at);
        """;

    /// <summary>
    /// v2 is append-only: legacy snapshots remain readable as evidence, while current
    /// sync_items and immutable command receipts form the authoritative data plane.
    /// </summary>
    public const string Migration5 = """
        ALTER TABLE sync_items ADD COLUMN client_revision INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE sync_items ADD COLUMN device_id TEXT NOT NULL DEFAULT '';
        ALTER TABLE sync_items ADD COLUMN origin_operation_id TEXT;
        ALTER TABLE sync_items ADD COLUMN schema_version INTEGER NOT NULL DEFAULT 2;
        ALTER TABLE sync_changes ADD COLUMN epoch TEXT;
        ALTER TABLE sync_changes ADD COLUMN origin_operation_id TEXT;
        ALTER TABLE sync_changes ADD COLUMN schema_version INTEGER NOT NULL DEFAULT 2;
        ALTER TABLE attachments ADD COLUMN server_revision INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE attachments ADD COLUMN deleted INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE attachments ADD COLUMN deleted_at INTEGER;
        ALTER TABLE attachments ADD COLUMN added_at_utc TEXT;

        CREATE INDEX IF NOT EXISTS ix_sync_changes_user_seq ON sync_changes(user_id, seq);
        CREATE INDEX ix_sync_changes_revision ON sync_changes(user_id, server_revision, seq);
        CREATE INDEX ix_sync_items_origin ON sync_items(user_id, origin_operation_id);

        CREATE TABLE sync_epochs(
            user_id TEXT PRIMARY KEY REFERENCES users(id) ON DELETE CASCADE,
            epoch TEXT NOT NULL,
            migration_state TEXT NOT NULL,
            cursor INTEGER NOT NULL DEFAULT 0,
            floor INTEGER NOT NULL DEFAULT 0,
            created_at INTEGER NOT NULL);
        CREATE TABLE legacy_backup_archives(
            id TEXT PRIMARY KEY,
            user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            device_id TEXT NOT NULL,
            content_sha256 TEXT NOT NULL,
            body_json TEXT NOT NULL,
            received_at INTEGER NOT NULL,
            import_state TEXT NOT NULL DEFAULT 'pending',
            UNIQUE(user_id, device_id, content_sha256));
        CREATE TABLE sync_commands(
            user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            operation_id TEXT NOT NULL,
            device_id TEXT NOT NULL,
            base_server_revision INTEGER NOT NULL,
            base_proof_json TEXT NOT NULL,
            kind TEXT NOT NULL,
            item_key TEXT NOT NULL,
            request_sha256 TEXT NOT NULL,
            outcome TEXT NOT NULL,
            server_revision INTEGER,
            receipt_json TEXT NOT NULL,
            created_at INTEGER NOT NULL,
            PRIMARY KEY(user_id, operation_id));
        CREATE INDEX ix_sync_commands_origin ON sync_commands(user_id, device_id, operation_id);
        CREATE TABLE sync_read_proofs(
            user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            device_id TEXT NOT NULL,
            kind TEXT NOT NULL,
            item_key TEXT NOT NULL,
            server_revision INTEGER NOT NULL,
            deleted INTEGER NOT NULL,
            payload_json TEXT,
            PRIMARY KEY(user_id,device_id,kind,item_key));
        CREATE TABLE sync_snapshots(
            id TEXT PRIMARY KEY,
            user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            sequence INTEGER NOT NULL,
            epoch TEXT NOT NULL,
            floor INTEGER NOT NULL,
            cursor INTEGER NOT NULL,
            content_sha256 TEXT NOT NULL,
            body_json TEXT NOT NULL,
            created_at INTEGER NOT NULL,
            UNIQUE(user_id, sequence));
        CREATE TABLE sync_snapshot_items(
            snapshot_id TEXT NOT NULL REFERENCES sync_snapshots(id) ON DELETE CASCADE,
            user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            device_id TEXT NOT NULL,
            kind TEXT NOT NULL,
            item_key TEXT NOT NULL,
            server_revision INTEGER NOT NULL,
            deleted INTEGER NOT NULL,
            payload_json TEXT,
            attachments_json TEXT NOT NULL DEFAULT '[]',
            PRIMARY KEY(snapshot_id, kind, item_key));
        CREATE INDEX ix_sync_snapshot_revision
            ON sync_snapshot_items(snapshot_id, kind, item_key, server_revision);
        CREATE TABLE sync_migration_conflicts(
            id TEXT PRIMARY KEY,
            user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            kind TEXT NOT NULL,
            item_key TEXT NOT NULL,
            base_server_revision INTEGER NOT NULL,
            authoritative_json TEXT,
            local_payload_json TEXT,
            local_client_revision INTEGER NOT NULL,
            source TEXT NOT NULL,
            provenance_json TEXT NOT NULL,
            status TEXT NOT NULL,
            created_at INTEGER NOT NULL,
            resolved_at INTEGER,
            resolution_operation_id TEXT);
        CREATE INDEX ix_sync_migration_pending
            ON sync_migration_conflicts(user_id, status, kind, item_key);
        CREATE UNIQUE INDEX ux_sync_migration_source
            ON sync_migration_conflicts(user_id, source, kind, item_key, provenance_json)
            WHERE status = 'pending';

        ALTER TABLE mobile_pairings ADD COLUMN claim_reference TEXT;
        ALTER TABLE mobile_pairings ADD COLUMN recovery_expires_at INTEGER;
        ALTER TABLE mobile_pairings ADD COLUMN recovery_key BLOB;
        ALTER TABLE mobile_pairings ADD COLUMN device_code_cipher TEXT;
        ALTER TABLE mobile_pairings ADD COLUMN recovery_payload TEXT;
        CREATE INDEX ix_mobile_pairings_claim ON mobile_pairings(user_id, claim_reference);
        """;

    public const string Migration6 = """
        ALTER TABLE sync_items ADD COLUMN task_version INTEGER;
        ALTER TABLE sync_changes ADD COLUMN task_version INTEGER;
        CREATE TABLE sync_task_versions(
            user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            task_key TEXT NOT NULL,
            version INTEGER NOT NULL,
            server_revision INTEGER NOT NULL,
            deleted INTEGER NOT NULL,
            payload_json TEXT,
            attachments_json TEXT NOT NULL,
            PRIMARY KEY(user_id,task_key,version));

        UPDATE sync_items SET task_version=1 WHERE kind='task';
        INSERT OR IGNORE INTO sync_task_versions(user_id,task_key,version,server_revision,deleted,payload_json,attachments_json)
        SELECT i.user_id,lower(CASE WHEN lower(substr(i.item_key,1,5))='task.' THEN substr(i.item_key,6) ELSE i.item_key END),
               1,i.server_revision,i.deleted,i.payload_json,
               (SELECT json_group_array(json_object(
                   'id',a.id,'taskId',a.task_id,'fileName',a.file_name,'sizeBytes',a.size_bytes,
                   'sha256',a.sha256,'addedAtUtc',COALESCE(a.added_at_utc,'1970-01-01T00:00:00Z'),
                   'serverRevision',a.server_revision,'deleted',json('false')))
                FROM attachments a WHERE a.user_id=i.user_id AND a.deleted=0 AND i.deleted=0
                  AND lower(a.task_id)=lower(CASE WHEN lower(substr(i.item_key,1,5))='task.' THEN substr(i.item_key,6) ELSE i.item_key END))
        FROM sync_items i WHERE i.kind='task' ORDER BY i.server_revision DESC;
        UPDATE sync_changes AS c SET task_version=1 WHERE c.kind='task' AND EXISTS(
            SELECT 1 FROM sync_items i WHERE i.user_id=c.user_id AND i.kind=c.kind
                AND i.item_key=c.item_key AND i.server_revision=c.server_revision);
        """;
}
