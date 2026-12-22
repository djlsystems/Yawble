-- 0119 the "Ready on this computer" checklist gets a sixth kind: 'notLinked', an integration the original team is linked to
-- on this computer and the copy made from it is not (subject: the sort, cli, mcp, api, website or email, then "|" and the
-- integration's id). Written only for an import as a copy; checked again on each read.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
--
-- A CHECK cannot be changed in place, so the table is rebuilt with the same columns, key and rows and the wider list of kinds.
CREATE TABLE team_ready_items_new (
    team_id    INTEGER NOT NULL REFERENCES teams(id) ON DELETE CASCADE,
    kind       TEXT    NOT NULL CHECK (kind IN ('secret', 'signIn', 'path', 'programWaiting', 'cliMissing', 'notLinked')),
    name       TEXT    NOT NULL,
    subject    TEXT    NOT NULL DEFAULT '',
    fails      TEXT    NOT NULL,
    fix        TEXT    NOT NULL,
    created_at TEXT    NOT NULL,
    PRIMARY KEY (team_id, kind, name, subject)
) STRICT, WITHOUT ROWID;

INSERT INTO team_ready_items_new (team_id, kind, name, subject, fails, fix, created_at)
SELECT team_id, kind, name, subject, fails, fix, created_at FROM team_ready_items;

DROP TABLE team_ready_items;
ALTER TABLE team_ready_items_new RENAME TO team_ready_items;
