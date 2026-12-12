-- 0100 every team's folder name is stored, so a team can be renamed without moving anything on disk.
-- teams.folder: the name of the team's folder under <app data>/teams (its members' clones and homes, its documents,
-- its shared view), unique ignoring case. A team already here keeps the folder it has: its name. A team made from now
-- on gets a folder named after its key (a digit added when that folder is taken) with a team.json holding its uid.
-- teams.branch_name: the part of the team's branches (team/<part>, members/<part>/<member>) that a rename keeps; NULL
-- while the team has its first name, whose branches are made from that name as before.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
ALTER TABLE teams ADD COLUMN folder TEXT NULL;
ALTER TABLE teams ADD COLUMN branch_name TEXT NULL;
UPDATE teams SET folder = name;
CREATE UNIQUE INDEX ux_teams_folder ON teams (folder COLLATE NOCASE);
