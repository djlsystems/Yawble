-- 0117 the "Ready on this computer" checklist of a team that was imported or moved here.
-- team_ready_items: one row per thing the team still needs on this computer, written after the import or move: a secret
-- to set (kind 'secret'; subject 'env' for a team variable, 'connection' for a Connection), an agent CLI to sign in to
-- ('signIn'), a folder binding to map ('path'), a program waiting for a dependency ('programWaiting', name is the host
-- task's name), a member's agent CLI that is not installed ('cliMissing'). fails says what does not work until it is done,
-- fix what the person does. Each row is checked again when the checklist is read; one that is done is not shown.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
CREATE TABLE team_ready_items (
    team_id    INTEGER NOT NULL REFERENCES teams(id) ON DELETE CASCADE,
    kind       TEXT    NOT NULL CHECK (kind IN ('secret', 'signIn', 'path', 'programWaiting', 'cliMissing')),
    name       TEXT    NOT NULL,
    subject    TEXT    NOT NULL DEFAULT '',
    fails      TEXT    NOT NULL,
    fix        TEXT    NOT NULL,
    created_at TEXT    NOT NULL,
    PRIMARY KEY (team_id, kind, name, subject)
) STRICT, WITHOUT ROWID;
