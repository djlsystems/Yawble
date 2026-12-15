-- 0103 host tasks with a different command on some systems.
-- host_tasks.os_commands: JSON object {"windows": {"program": "...", "args": [...]}, "linux": ..., "macos": ...}; '{}' (the one
--   command in program and args runs everywhere) by default, so every task saved before keeps its definition and its hash.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
ALTER TABLE host_tasks ADD COLUMN os_commands TEXT NOT NULL DEFAULT '{}';
