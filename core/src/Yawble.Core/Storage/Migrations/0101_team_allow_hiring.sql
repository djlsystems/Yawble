-- 0101 the team setting "Allow new hiring": whether the Manager may hire new members. On by default; the person turns it off per team (teams.allowHiring).
ALTER TABLE teams ADD COLUMN allow_hiring INTEGER NOT NULL DEFAULT 1;
