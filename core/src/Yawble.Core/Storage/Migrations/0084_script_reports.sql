-- 0084 what a script reported (report() in the yawble module): one line of text per report, kept per team's use of
-- the script, shown on its member's pane. Append-only: never edit this file once shipped; change the schema in a later
-- numbered step.
--
-- script_reports: use_id is the team's use (deleted with it). run_id is the run that reported, kept as a plain number
-- (runs are pruned by age; a report outlives its run). test: reported by a Test run. at: ISO 8601 UTC. The app keeps
-- each use's newest reports only (ScriptStore.ReportsKept).
CREATE TABLE script_reports (
    id      INTEGER PRIMARY KEY AUTOINCREMENT,
    use_id  INTEGER NOT NULL REFERENCES script_uses(id) ON DELETE CASCADE,
    run_id  INTEGER NOT NULL,
    text    TEXT NOT NULL,
    test    INTEGER NOT NULL DEFAULT 0,
    at      TEXT NOT NULL
);
CREATE INDEX ix_script_reports_use ON script_reports(use_id, id);
