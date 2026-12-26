-- 0129 a program's "Runs at once" can be saved up to 16, the limit the app has always had. 0091 added the column with a check of 1 to 8,
-- so 9 to 16 was refused by the database. The column is replaced by one with the check 1 to 16: every stored value is copied as it is.
-- The table is not rebuilt (other tables point at it and it has a trigger and a unique index); the column ends last in the table.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
ALTER TABLE host_tasks ADD COLUMN runs_at_once_wide INTEGER NOT NULL DEFAULT 1 CHECK (runs_at_once_wide BETWEEN 1 AND 16);
UPDATE host_tasks SET runs_at_once_wide = runs_at_once;
ALTER TABLE host_tasks DROP COLUMN runs_at_once;
ALTER TABLE host_tasks RENAME COLUMN runs_at_once_wide TO runs_at_once;
