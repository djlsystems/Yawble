-- 0076 the pull request the app opens (or finds open) for a finished deliverable's team branch, one row per team
-- repository, written after the run that declared the deliverable complete has pushed it. The app never merges one.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.

CREATE TABLE deliverable_pull_requests (
    deliverable INTEGER NOT NULL,
    team_id     INTEGER NOT NULL,
    -- 'main' for the team's main repository, else the name of one of its other writable repositories.
    repo        TEXT    NOT NULL,
    head        TEXT    NOT NULL,
    base        TEXT    NOT NULL,
    -- 'opened': the app opened it; 'existing': one was already open for the head; 'none': none (reason says why).
    state       TEXT    NOT NULL CHECK (state IN ('opened', 'existing', 'none')),
    -- Its web address, or what the CLI answered when it gave no address; NULL for 'none'.
    url         TEXT    NULL,
    reason      TEXT    NULL,
    at          TEXT    NOT NULL,
    PRIMARY KEY (deliverable, repo)
);
