-- 0066 a Manager's proposals of scripts.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
--
-- script_proposals: a Manager that sees its team do the same known steps again proposes a script for them
-- (script_propose). The person answers on the Scripts page: 'created' (a script was made from it, script_id), 'later'
-- (not now) or 'never' (do not suggest this again: the Manager is told so). At most one proposal of a team is 'open'.
-- files: the Manager's draft files as a JSON object of path to text, or NULL.
CREATE TABLE script_proposals (
    id          INTEGER PRIMARY KEY AUTOINCREMENT,
    team_id     INTEGER NOT NULL REFERENCES teams(id) ON DELETE CASCADE,
    name        TEXT    NOT NULL,
    does        TEXT    NOT NULL,
    replaces    TEXT    NOT NULL,
    trigger     TEXT    NULL,
    files       TEXT    NULL,
    proposed_by TEXT    NOT NULL,
    state       TEXT    NOT NULL DEFAULT 'open' CHECK (state IN ('open', 'created', 'later', 'never')),
    script_id   INTEGER NULL,
    created_at  TEXT    NOT NULL,
    answered_at TEXT    NULL
) STRICT;
CREATE INDEX ix_script_proposals_team ON script_proposals(team_id, id DESC);
