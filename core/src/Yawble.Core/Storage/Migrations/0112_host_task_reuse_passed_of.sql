-- 0112 host programs: the programs whose pass a program may skip.
-- host_tasks.reuse_passed_of: JSON list of program names; '[]' (none) by default, so every task saved before keeps its meaning.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
ALTER TABLE host_tasks ADD COLUMN reuse_passed_of TEXT NOT NULL DEFAULT '[]';
