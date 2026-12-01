-- 0077 whether the app opens pull requests for a repository: the person's per-repository setting "Pull requests: open
-- automatically / never (the team merges into the base branch directly)". The main repository's setting is the team's.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
--
-- repo: "main" for the team's primary repository (team_repos), else an extra repository's name (team_extra_repos).
-- mode: 'never' (no row: 'auto', the app opens them, as before). Kept apart from team_repo_hosts so its rows come and
-- go with the provider override alone.
CREATE TABLE team_repo_pull_requests (
    team_id    INTEGER NOT NULL REFERENCES teams(id) ON DELETE CASCADE,
    repo       TEXT    NOT NULL COLLATE NOCASE,
    mode       TEXT    NOT NULL CHECK (mode IN ('auto', 'never')),
    updated_at TEXT    NOT NULL,
    PRIMARY KEY (team_id, repo)
) STRICT;

-- A deliverable's row for a repository set to never: 'direct' (no pull request; reason says where the work landed).
-- The state's CHECK cannot be altered in place, so the table is rebuilt with every row kept (nothing references it).
CREATE TABLE deliverable_pull_requests_0077 (
    deliverable INTEGER NOT NULL,
    team_id     INTEGER NOT NULL,
    -- 'main' for the team's main repository, else the name of one of its other writable repositories.
    repo        TEXT    NOT NULL,
    head        TEXT    NOT NULL,
    base        TEXT    NOT NULL,
    -- 'opened': the app opened it; 'existing': one was already open for the head; 'none': none (reason says why);
    -- 'direct': the repository is set to never (reason says where the work landed).
    state       TEXT    NOT NULL CHECK (state IN ('opened', 'existing', 'none', 'direct')),
    -- Its web address, or what the CLI answered when it gave no address; NULL for 'none' and 'direct'.
    url         TEXT    NULL,
    reason      TEXT    NULL,
    at          TEXT    NOT NULL,
    PRIMARY KEY (deliverable, repo)
);
INSERT INTO deliverable_pull_requests_0077 (deliverable, team_id, repo, head, base, state, url, reason, at)
SELECT deliverable, team_id, repo, head, base, state, url, reason, at FROM deliverable_pull_requests;
DROP TABLE deliverable_pull_requests;
ALTER TABLE deliverable_pull_requests_0077 RENAME TO deliverable_pull_requests;
