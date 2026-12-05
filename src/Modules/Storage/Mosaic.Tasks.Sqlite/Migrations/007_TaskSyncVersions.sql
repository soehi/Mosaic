ALTER TABLE task_sync_state ADD COLUMN task_version INTEGER CHECK(task_version > 0);

ALTER TABLE sync_outbox RENAME TO sync_outbox_previous;
CREATE TABLE sync_outbox (
  sequence INTEGER PRIMARY KEY,
  operation_id TEXT UNIQUE NOT NULL,
  kind TEXT NOT NULL CHECK(kind IN('task','setting')),
  item_key TEXT NOT NULL,
  command_json TEXT NOT NULL,
  deleted INTEGER NOT NULL CHECK(deleted IN(0,1)),
  base_proof_json TEXT,
  snapshot_id TEXT,
  attempts INTEGER NOT NULL DEFAULT 0,
  created_at TEXT NOT NULL,
  frozen_command_json TEXT,
  frozen_account TEXT
);
INSERT INTO sync_outbox(operation_id,kind,item_key,command_json,deleted,base_proof_json,snapshot_id,attempts,created_at)
SELECT o.operation_id,o.kind,o.item_key,o.command_json,COALESCE(t.deleted,0),o.base_proof_json,o.snapshot_id,o.attempts,o.created_at
FROM sync_outbox_previous o
LEFT JOIN task_sync_state t ON o.kind='task' AND t.task_id=lower(substr(o.item_key,6))
ORDER BY o.created_at,o.operation_id;
DROP TABLE sync_outbox_previous;
CREATE INDEX ix_sync_outbox_item ON sync_outbox(kind,item_key,sequence);
