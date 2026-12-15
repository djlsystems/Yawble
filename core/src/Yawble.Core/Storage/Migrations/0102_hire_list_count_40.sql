-- 0102 a hire list row may ask for up to 40 of its role (it was 20).
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
--
-- A CHECK cannot be changed in place, so the table is rebuilt with the same columns, the same rows and the wider
-- range on hire_count; ratio_every keeps 1-10. Nothing else refers to team_hire_list.
CREATE TABLE team_hire_list_new (
    team_id     INTEGER NOT NULL REFERENCES teams(id) ON DELETE CASCADE,
    role        TEXT    NOT NULL COLLATE NOCASE,
    agent       TEXT    NOT NULL,
    model       TEXT    NULL,
    position    INTEGER NOT NULL,
    hire_count  INTEGER NULL CHECK (hire_count IS NULL OR hire_count BETWEEN 1 AND 40),
    ratio_of    TEXT    NULL COLLATE NOCASE,
    ratio_every INTEGER NULL CHECK (ratio_every IS NULL OR ratio_every BETWEEN 1 AND 10),
    PRIMARY KEY (team_id, role)
) STRICT;

INSERT INTO team_hire_list_new (team_id, role, agent, model, position, hire_count, ratio_of, ratio_every)
SELECT team_id, role, agent, model, position, hire_count, ratio_of, ratio_every FROM team_hire_list;

DROP TABLE team_hire_list;
ALTER TABLE team_hire_list_new RENAME TO team_hire_list;
