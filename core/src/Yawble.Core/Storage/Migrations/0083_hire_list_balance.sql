-- 0083 how many of a role a team's hire list asks for.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
--
-- team_hire_list.hire_count: hire this many of the row's role (1-20). team_hire_list.ratio_of and ratio_every: one of the
-- row's role for every ratio_every (1-10) busy members of ratio_of, another role on the same team's list (kept in step by
-- the app when a role is renamed). A row has a count, a ratio (both ratio columns) or neither; all NULL is no setting,
-- as every row before this step. The app checks these before saving (bad_hire_list); the CHECKs only hold the ranges.
ALTER TABLE team_hire_list ADD COLUMN hire_count INTEGER NULL CHECK (hire_count IS NULL OR hire_count BETWEEN 1 AND 20);
ALTER TABLE team_hire_list ADD COLUMN ratio_of TEXT NULL COLLATE NOCASE;
ALTER TABLE team_hire_list ADD COLUMN ratio_every INTEGER NULL CHECK (ratio_every IS NULL OR ratio_every BETWEEN 1 AND 10);
