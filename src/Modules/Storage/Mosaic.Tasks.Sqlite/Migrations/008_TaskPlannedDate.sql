ALTER TABLE tasks ADD COLUMN planned_date_utc TEXT;

CREATE INDEX ix_tasks_planned_date ON tasks(planned_date_utc) WHERE planned_date_utc IS NOT NULL;
