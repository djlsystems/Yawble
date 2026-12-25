-- 0123 what a team move made on this computer: one row for each Connection, API, website, mailbox, MCP server or CLI entry the move created,
-- written in the same transaction as the entry itself, so there is never an entry without its record or the reverse. Rollback and the guarded
-- "Remove what the move made" read it.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
--
-- Keyed by move_id, not by team: the rows outlive the team row (the person may delete the new team first). They are dropped after 14 days,
-- when the notes are dismissed. Remove drops the row of each entry it removed and of each that is gone; the row of an entry it kept stays.
-- type: connection, api, website, email, mcp or cli. row_id is the id of the entry in its own table (those tables never give an id again);
-- row_uid is the Connection's uid (NULL for the other kinds), so a row deleted and made again under the same name is another row.
-- fingerprint: SHA-256 (hex) of the columns the move saved, taken again when Remove runs; it holds no secret.
-- open_fields: JSON list of the names of the non-secret fields the move left open (the fingerprint takes them by name only).
CREATE TABLE move_created (
    id          INTEGER PRIMARY KEY AUTOINCREMENT,
    move_id     TEXT    NOT NULL,
    type        TEXT    NOT NULL CHECK (type IN ('connection', 'api', 'website', 'email', 'mcp', 'cli')),
    row_id      INTEGER NOT NULL,
    row_uid     BLOB    NULL CHECK (row_uid IS NULL OR length(row_uid) = 16),
    name        TEXT    NOT NULL,
    made_at     TEXT    NOT NULL,
    fingerprint TEXT    NOT NULL,
    open_fields TEXT    NOT NULL DEFAULT '[]'
) STRICT;
CREATE UNIQUE INDEX ux_move_created_row ON move_created (move_id, type, row_id);
CREATE INDEX ix_move_created_made_at ON move_created (made_at);
