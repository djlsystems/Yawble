-- 0069 breakpoints: lines of a script's files where a Debug run stops.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.

-- script_breakpoints: one row per line. Kept per script here, not in the script's files or its saved versions.
-- path: the file inside the script's folder, with forward slashes. line: counted from 1.
CREATE TABLE script_breakpoints (
    script_id INTEGER NOT NULL REFERENCES scripts(id) ON DELETE CASCADE,
    path      TEXT    NOT NULL,
    line      INTEGER NOT NULL CHECK (line >= 1),
    PRIMARY KEY (script_id, path, line)
) STRICT;

-- script_runs.debug = 1: a Debug run (the person started it with Debug in the window; it stops at breakpoints).
ALTER TABLE script_runs ADD COLUMN debug INTEGER NOT NULL DEFAULT 0;
