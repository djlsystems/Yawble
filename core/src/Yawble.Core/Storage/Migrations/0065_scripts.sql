-- yawble:foreign-keys-off
-- 0065 scripts: a team's script is a folder of JavaScript files run by Node.js in the team's sandbox.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
--
-- members is rebuilt for its CHECK: a member's kind is also 'script' (SQLite's 12-step change: the migrator runs this
-- file with foreign keys off and checks them before it commits). Ids are never reused: the AUTOINCREMENT counter is
-- kept aside and put back.
CREATE TEMP TABLE seq_0065 AS SELECT name, seq FROM sqlite_sequence WHERE name = 'members';

CREATE TABLE members_0065 (
    id           INTEGER PRIMARY KEY AUTOINCREMENT,
    team_id      INTEGER NOT NULL REFERENCES teams(id) ON DELETE CASCADE,
    name         TEXT    NOT NULL COLLATE NOCASE,
    role         TEXT    NOT NULL CHECK (role IN ('manager', 'member')),
    cli          TEXT    NOT NULL DEFAULT 'claude',
    instructions TEXT    NOT NULL DEFAULT '',
    created_at   TEXT    NOT NULL, given_name TEXT NULL, kind TEXT NOT NULL DEFAULT 'agent' CHECK (kind IN ('agent', 'workflow', 'script')), workflow_id INTEGER NULL REFERENCES workflows(id), workflow_version INTEGER NULL, settings TEXT NULL, bindings TEXT NULL, workflow_timeout_min INTEGER NULL, hire_role TEXT NULL, workflow_max_tells INTEGER NULL,
    UNIQUE (team_id, name)
) STRICT;
INSERT INTO members_0065 (id, team_id, name, role, cli, instructions, created_at, given_name, kind, workflow_id, workflow_version, settings, bindings, workflow_timeout_min, hire_role, workflow_max_tells)
    SELECT id, team_id, name, role, cli, instructions, created_at, given_name, kind, workflow_id, workflow_version, settings, bindings, workflow_timeout_min, hire_role, workflow_max_tells FROM members;
DROP TABLE members;
ALTER TABLE members_0065 RENAME TO members;
CREATE UNIQUE INDEX ux_members_manager ON members(team_id) WHERE role = 'manager';

DELETE FROM sqlite_sequence WHERE name IN (SELECT name FROM seq_0065);
INSERT INTO sqlite_sequence (name, seq) SELECT name, seq FROM seq_0065;
DROP TABLE seq_0065;

-- scripts: one row per script, an index of the folder <data>/scripts/<team id>/<key> (the folder holds the files and
-- their saved versions; saved_commit is the version triggers, tells and agents run). A script is one member of its
-- team (member_id, kind 'script'); deleting the member deletes the script. timeout_min NULL: a run has no timeout.
-- failure_decision_seq: the open decision card three failed runs in a row raised.
CREATE TABLE scripts (
    id                   INTEGER PRIMARY KEY AUTOINCREMENT,
    team_id              INTEGER NOT NULL REFERENCES teams(id) ON DELETE CASCADE,
    key                  TEXT    NOT NULL,
    name                 TEXT    NOT NULL,
    description          TEXT    NOT NULL DEFAULT '',
    member_id            INTEGER NOT NULL UNIQUE REFERENCES members(id) ON DELETE CASCADE,
    saved_commit         TEXT    NULL,
    timeout_min          INTEGER NULL,
    max_tells            INTEGER NOT NULL DEFAULT 20,
    failure_decision_seq INTEGER NULL,
    created_at           TEXT    NOT NULL,
    updated_at           TEXT    NOT NULL,
    UNIQUE (team_id, key)
) STRICT;

-- script_runs: one row per run. started_by: 'trigger:<id>', 'tell', 'agent:<member>', 'person', 'test'. commit_sha: the
-- saved version it ran; working = 1: the working files (a run from the designer). log: the last part of its output.
CREATE TABLE script_runs (
    id         INTEGER PRIMARY KEY AUTOINCREMENT,
    script_id  INTEGER NOT NULL REFERENCES scripts(id) ON DELETE CASCADE,
    started_by TEXT    NOT NULL,
    input      TEXT    NULL,
    status     TEXT    NOT NULL CHECK (status IN ('running', 'succeeded', 'failed', 'stopped', 'timed_out', 'interrupted', 'skipped')),
    exit_code  INTEGER NULL,
    reason     TEXT    NULL,
    result     TEXT    NULL,
    commit_sha TEXT    NULL,
    test       INTEGER NOT NULL DEFAULT 0,
    working    INTEGER NOT NULL DEFAULT 0,
    restarts   INTEGER NOT NULL DEFAULT 0,
    started_at TEXT    NOT NULL,
    ended_at   TEXT    NULL,
    log        TEXT    NOT NULL DEFAULT ''
) STRICT;
CREATE INDEX ix_script_runs_script ON script_runs(script_id, id DESC);
CREATE INDEX ix_script_runs_running ON script_runs(status) WHERE status = 'running';

-- script_saved: values a script keeps between its runs (saved.set). test = 1: a Test run's own values.
CREATE TABLE script_saved (
    script_id INTEGER NOT NULL REFERENCES scripts(id) ON DELETE CASCADE,
    test      INTEGER NOT NULL DEFAULT 0,
    name      TEXT    NOT NULL,
    value     TEXT    NOT NULL,
    PRIMARY KEY (script_id, test, name)
) STRICT;

-- script_tells: the waiting tells a run sent, in order, each with the deliverable it opened and a fingerprint of the
-- tell: a run started again after a restart is handed the deliverable of the matching tell and opens no second one.
CREATE TABLE script_tells (
    run_id      INTEGER NOT NULL REFERENCES script_runs(id) ON DELETE CASCADE,
    ordinal     INTEGER NOT NULL,
    fingerprint TEXT    NOT NULL,
    deliverable INTEGER NOT NULL,
    team        TEXT    NOT NULL,
    member      TEXT    NOT NULL,
    PRIMARY KEY (run_id, ordinal)
) STRICT;
