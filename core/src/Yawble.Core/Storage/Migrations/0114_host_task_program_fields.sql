-- 0114 host programs: descriptive fields a program may carry (not pinned, never change what runs).
-- host_tasks.usual_duration_sec: NULL or how long a run usually takes. results_file: NULL or the repository-relative file or glob the program writes.
-- prints_progress: NULL (unknown), 0 or 1. exit_codes: NULL or free text on what the exit codes mean.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
ALTER TABLE host_tasks ADD COLUMN usual_duration_sec INTEGER NULL;
ALTER TABLE host_tasks ADD COLUMN results_file TEXT NULL;
ALTER TABLE host_tasks ADD COLUMN prints_progress INTEGER NULL;
ALTER TABLE host_tasks ADD COLUMN exit_codes TEXT NULL;
