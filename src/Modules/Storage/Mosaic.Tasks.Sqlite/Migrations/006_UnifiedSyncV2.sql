ALTER TABLE task_attachments ADD COLUMN server_revision INTEGER NOT NULL DEFAULT 0;
CREATE TABLE sync_meta (
  key TEXT PRIMARY KEY NOT NULL,
  value TEXT NOT NULL
);
INSERT INTO sync_meta(key,value) VALUES('cursor','0');
CREATE TABLE task_sync_state (
  task_id TEXT PRIMARY KEY NOT NULL,
  server_revision INTEGER NOT NULL DEFAULT 0 CHECK(server_revision >= 0),
  deleted INTEGER NOT NULL DEFAULT 0 CHECK(deleted IN(0,1)),
  tombstone_revision INTEGER NOT NULL DEFAULT 0 CHECK(tombstone_revision >= 0),
  source_operation TEXT,
  base_proof_json TEXT,
  snapshot_id TEXT,
  payload_json TEXT,
  updated_at TEXT NOT NULL
);
CREATE TABLE sync_outbox (
  operation_id TEXT PRIMARY KEY NOT NULL,
  kind TEXT NOT NULL CHECK(kind IN('task','setting')),
  item_key TEXT NOT NULL,
  command_json TEXT NOT NULL,
  base_proof_json TEXT,
  snapshot_id TEXT,
  attempts INTEGER NOT NULL DEFAULT 0,
  created_at TEXT NOT NULL,
  UNIQUE(kind,item_key)
);
CREATE TABLE sync_conflicts (
  operation_id TEXT PRIMARY KEY NOT NULL,
  kind TEXT NOT NULL,
  item_key TEXT NOT NULL,
  base_server_revision INTEGER NOT NULL,
  authoritative_json TEXT NOT NULL,
  local_payload_json TEXT,
  created_at TEXT NOT NULL
);
CREATE TABLE sync_restore_stage (
  kind TEXT NOT NULL,
  item_key TEXT NOT NULL,
  payload_json TEXT,
  server_revision INTEGER NOT NULL,
  deleted INTEGER NOT NULL,
  attachments_json TEXT NOT NULL DEFAULT '[]',
  PRIMARY KEY(kind,item_key)
);
CREATE TABLE sync_restore_meta (
  key TEXT PRIMARY KEY NOT NULL,
  value TEXT NOT NULL
);
CREATE INDEX ix_sync_outbox_created ON sync_outbox(created_at,operation_id);
