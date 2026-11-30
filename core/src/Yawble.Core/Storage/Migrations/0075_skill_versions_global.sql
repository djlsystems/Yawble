-- 0075 skill versions for a skill that belongs to no team: the Concierge's lessons (concierge_retros) are versioned as a
-- team's team_retros is. team_id becomes NULL-able (NULL: a global skill).
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
CREATE TABLE skill_versions_0075 (
    id             INTEGER PRIMARY KEY AUTOINCREMENT,
    team_id        INTEGER NULL REFERENCES teams(id) ON DELETE CASCADE,
    name           TEXT    NOT NULL,
    version        INTEGER NOT NULL,
    body           TEXT    NOT NULL,
    writer         TEXT    NOT NULL,
    deliverable_id INTEGER NULL,
    restored_from  INTEGER NULL,
    written_at     TEXT    NOT NULL
) STRICT;
INSERT INTO skill_versions_0075 (id, team_id, name, version, body, writer, deliverable_id, restored_from, written_at)
    SELECT id, team_id, name, version, body, writer, deliverable_id, restored_from, written_at FROM skill_versions;
DROP TABLE skill_versions;
ALTER TABLE skill_versions_0075 RENAME TO skill_versions;
-- One version number per skill: a global skill's versions share the key 0 (no team has id 0).
CREATE UNIQUE INDEX ux_skill_versions ON skill_versions(COALESCE(team_id, 0), name, version);
