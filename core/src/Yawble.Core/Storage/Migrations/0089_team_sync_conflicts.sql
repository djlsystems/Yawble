-- 0089 a member's work that does not merge cleanly with its synced branch is kept apart from teams.sync_note.
-- team_sync_conflicts: one row per member branch whose fetched work is parked (it conflicts with the branch), per
--   repository: repo '' is the team's main repository, else the extra repository's name. since is when the conflict was
--   first seen (ISO 8601 UTC); a later sync or fetch-back that sees the same conflict keeps it. The row goes when the
--   branch contains the parked work.
-- teams.sync_note now holds only what the person must act on (the team branch's conflict, a fetch-back that failed);
--   teams.sync_note_at is when it last changed. Lines an older version kept there about parked member work are not
--   counted any more (the app reads past them) and go with the next sync.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
CREATE TABLE team_sync_conflicts (
    team_id INTEGER NOT NULL REFERENCES teams(id) ON DELETE CASCADE,
    repo    TEXT    NOT NULL DEFAULT '',
    branch  TEXT    NOT NULL,
    member  TEXT    NOT NULL,
    files   TEXT    NOT NULL,
    line    TEXT    NOT NULL,
    since   TEXT    NOT NULL,
    PRIMARY KEY (team_id, repo, branch)
) STRICT;
ALTER TABLE teams ADD COLUMN sync_note_at TEXT NULL;
UPDATE teams SET sync_note_at = strftime('%Y-%m-%dT%H:%M:%fZ', 'now') WHERE sync_note IS NOT NULL;
