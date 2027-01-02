-- 0135 what a team's Manager says a deliverable will need from the person: one list per deliverable, written whole by the
-- Manager's person_needs tool and read by needs.outlook. A list line approves nothing: no code reads one to let anything run.
-- lines is a JSON array of { key, kind, what, when, cards, request, done }; the state of each line is not stored, it is
-- read from the request itself. Deleted with its team. The rows are not carried when a team is exported or copied: their
-- request ids and cards are this computer's.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
CREATE TABLE person_needs (
    team_id     INTEGER NOT NULL REFERENCES teams(id) ON DELETE CASCADE,
    deliverable INTEGER NOT NULL,
    lines       TEXT    NOT NULL,
    updated_at  TEXT    NOT NULL,
    PRIMARY KEY (team_id, deliverable)
) STRICT;
