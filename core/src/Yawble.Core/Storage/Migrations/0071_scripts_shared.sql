-- yawble:foreign-keys-off
-- 0071 a script stands alone, and teams use it.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
--
-- Until now a script belonged to one team (scripts.team_id, scripts.member_id). Now `scripts` is the script alone
-- (its key, name, saved version, its Concierge's agent and model), and `script_uses` is one team's use of it: the
-- member of kind 'script' in that team, the timeout and tell limit, the failure decision. Runs and saved values are
-- a use's. Every script that exists becomes a script used by its one team, and its use keeps the script's id, so a
-- run, a saved value and a waiting folder fire (app_defaults 'scripts.folderQueue.<id>') stay with it.
--
-- The tables are rebuilt (SQLite's 12-step change: the migrator runs this file with foreign keys off and checks them
-- before it commits). Ids are never reused: the AUTOINCREMENT counters are kept aside and put back.
CREATE TEMP TABLE seq_0071 AS SELECT name, seq FROM sqlite_sequence WHERE name IN ('scripts', 'script_runs');

-- scripts: one row per script. key is unique in the app: where two teams had a script of the same key, the one made
-- first keeps it and the other is marked '~<id>' here; the app gives it '<key>-<team slug>' at its next start (a
-- team's slug needs more than SQL). folder: where the script's files still are when that is not <data>/scripts/<key>,
-- relative to <data>/scripts ('<team id>/<key>', the layout before this step); the app moves each folder once at its
-- start and clears this, and reads a folder it could not move from where it is.
CREATE TABLE scripts_0071 (
    id           INTEGER PRIMARY KEY AUTOINCREMENT,
    key          TEXT    NOT NULL UNIQUE,
    name         TEXT    NOT NULL,
    description  TEXT    NOT NULL DEFAULT '',
    saved_commit TEXT    NULL,
    code_agent   TEXT    NULL,
    code_model   TEXT    NULL,
    folder       TEXT    NULL,
    created_at   TEXT    NOT NULL,
    updated_at   TEXT    NOT NULL
) STRICT;
INSERT INTO scripts_0071 (id, key, name, description, saved_commit, code_agent, code_model, folder, created_at, updated_at)
    SELECT s.id,
           CASE WHEN EXISTS (SELECT 1 FROM scripts o WHERE o.key = s.key AND o.id < s.id) THEN '~' || s.id ELSE s.key END,
           s.name, s.description, s.saved_commit, s.code_agent, s.code_model, s.team_id || '/' || s.key, s.created_at, s.updated_at
    FROM scripts s;

-- script_uses: a team uses a script ("the script is enabled on the team"). member_id: the team's member of kind
-- 'script' that stands for it (its triggers, setting values and data folder are the member's); removing the member
-- removes the use with its runs and saved values, and the script stays. timeout_min NULL: a run has no timeout.
-- failure_decision_seq: the open decision card three failed runs in a row raised.
CREATE TABLE script_uses (
    id                   INTEGER PRIMARY KEY AUTOINCREMENT,
    script_id            INTEGER NOT NULL REFERENCES scripts(id) ON DELETE CASCADE,
    team_id              INTEGER NOT NULL REFERENCES teams(id) ON DELETE CASCADE,
    member_id            INTEGER NOT NULL UNIQUE REFERENCES members(id) ON DELETE CASCADE,
    timeout_min          INTEGER NULL,
    max_tells            INTEGER NOT NULL DEFAULT 20,
    failure_decision_seq INTEGER NULL,
    created_at           TEXT    NOT NULL,
    UNIQUE (script_id, team_id)
) STRICT;
CREATE INDEX ix_script_uses_team ON script_uses(team_id);
INSERT INTO script_uses (id, script_id, team_id, member_id, timeout_min, max_tells, failure_decision_seq, created_at)
    SELECT id, id, team_id, member_id, timeout_min, max_tells, failure_decision_seq, created_at FROM scripts;

DROP TABLE scripts;
ALTER TABLE scripts_0071 RENAME TO scripts;

-- script_runs: a run is a use's (use_id), so two teams' runs of one script are apart.
CREATE TABLE script_runs_0071 (
    id         INTEGER PRIMARY KEY AUTOINCREMENT,
    use_id     INTEGER NOT NULL REFERENCES script_uses(id) ON DELETE CASCADE,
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
    log        TEXT    NOT NULL DEFAULT '',
    debug      INTEGER NOT NULL DEFAULT 0
) STRICT;
INSERT INTO script_runs_0071 (id, use_id, started_by, input, status, exit_code, reason, result, commit_sha, test, working, restarts, started_at, ended_at, log, debug)
    SELECT id, script_id, started_by, input, status, exit_code, reason, result, commit_sha, test, working, restarts, started_at, ended_at, log, debug FROM script_runs;
DROP TABLE script_runs;
ALTER TABLE script_runs_0071 RENAME TO script_runs;
CREATE INDEX ix_script_runs_use ON script_runs(use_id, id DESC);
CREATE INDEX ix_script_runs_running ON script_runs(status) WHERE status = 'running';

-- script_saved: the values a script keeps between its runs are a use's: each team has its own.
CREATE TABLE script_saved_0071 (
    use_id INTEGER NOT NULL REFERENCES script_uses(id) ON DELETE CASCADE,
    test   INTEGER NOT NULL DEFAULT 0,
    name   TEXT    NOT NULL,
    value  TEXT    NOT NULL,
    PRIMARY KEY (use_id, test, name)
) STRICT;
INSERT INTO script_saved_0071 (use_id, test, name, value) SELECT script_id, test, name, value FROM script_saved;
DROP TABLE script_saved;
ALTER TABLE script_saved_0071 RENAME TO script_saved;

-- The counters: scripts and script_runs keep theirs, and a new use never gets the id of a script that was deleted.
DELETE FROM sqlite_sequence WHERE name IN ('scripts', 'script_runs', 'script_uses', 'scripts_0071', 'script_runs_0071');
INSERT INTO sqlite_sequence (name, seq) SELECT name, seq FROM seq_0071;
INSERT INTO sqlite_sequence (name, seq) SELECT 'script_uses', seq FROM seq_0071 WHERE name = 'scripts';
DROP TABLE seq_0071;

-- script_proposals.kind: 'new' (a Manager proposes a new script for its team) or 'enable' (it proposes that a script
-- that exists, script_id, be enabled on its team). state 'created' is the person's yes to either.
ALTER TABLE script_proposals ADD COLUMN kind TEXT NOT NULL DEFAULT 'new' CHECK (kind IN ('new', 'enable'));
