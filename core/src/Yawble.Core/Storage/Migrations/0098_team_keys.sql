-- 0098 every team has a uid and a key.
-- teams.uid: 16 bytes (a UUIDv7, big-endian), made once and never changed. teams.key: the team's short key (ENG), 2-10
-- upper-case letters and digits starting with a letter, unique ignoring case. teams.key_confirmed: 1 once the org
-- (the cloud) reserved the key; 0 while it is checked against this computer only. team_key_aliases: a team's old keys,
-- kept reserved for it. The existing teams' uids and keys are filled in by the migrator's code step for this migration
-- (Teams.TeamKeys.Backfill), in the same transaction.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
ALTER TABLE teams ADD COLUMN uid BLOB CHECK (uid IS NULL OR length(uid) = 16);
ALTER TABLE teams ADD COLUMN key TEXT CHECK (key IS NULL OR (key = upper(key) COLLATE BINARY AND length(key) BETWEEN 2 AND 10));
ALTER TABLE teams ADD COLUMN key_confirmed INTEGER NOT NULL DEFAULT 0 CHECK (key_confirmed IN (0, 1));
CREATE UNIQUE INDEX ux_teams_uid ON teams (uid);
CREATE UNIQUE INDEX ux_teams_key ON teams (key COLLATE NOCASE);

CREATE TABLE team_key_aliases (
    key        TEXT    PRIMARY KEY COLLATE NOCASE CHECK (key = upper(key) COLLATE BINARY),
    team_id    INTEGER NOT NULL REFERENCES teams(id) ON DELETE CASCADE,
    retired_at TEXT    NOT NULL
) STRICT;
CREATE INDEX ix_team_key_aliases_team ON team_key_aliases (team_id);
