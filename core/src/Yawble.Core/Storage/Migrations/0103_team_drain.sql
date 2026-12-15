-- 0103 pause and let current work finish: the team's drain. drain_state is 'draining' (new runs are held, going work is let finish)
-- or 'drained' (nothing of the team is working; it stays paused); NULL when the team is not draining. drain_prior is the state the
-- team had before it ('running' or 'paused'), restored when the drain fails or is cancelled. Kept in the row so a restart keeps both.
ALTER TABLE teams ADD COLUMN drain_state TEXT NULL;
ALTER TABLE teams ADD COLUMN drain_prior TEXT NULL;
ALTER TABLE teams ADD COLUMN drain_started_at TEXT NULL;
