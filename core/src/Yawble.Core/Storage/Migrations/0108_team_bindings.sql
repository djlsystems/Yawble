-- 0108 team bindings: the absolute paths that belong to this computer, kept apart from the team's own data.
-- team_bindings: one row per folder or program of the person's own that a team points at: the main repository the person
-- picked (kind 'main_repo'), a repository folder or local source of an extra repository ('extra_repo'), a team folder
-- ('team_folder'), an absolute host-task program ('host_task_program'), a folder trigger watching the host
-- ('watch_folder') and a folder a member's loosen block grants ('loosen_folder'). name is what tells two of one kind apart
-- (the repository's name, the task's name, the trigger's name, the path itself for a team folder, "member|access|path" for a
-- loosen grant). host_path is the path as this computer wrote it; os is the system it is valid on ('windows', 'macos' or
-- 'linux'), read from its shape. A path under the team's folder or the data folder is not a binding: it is stored relative
-- to its root with '/' (Teams/RelativePaths).
-- The rows are copied by the code step of this migration (Teams/TeamBindings.Backfill); the columns they were copied from
-- are unchanged.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
CREATE TABLE team_bindings (
    team_id   INTEGER NOT NULL REFERENCES teams(id) ON DELETE CASCADE,
    kind      TEXT    NOT NULL CHECK (kind IN ('main_repo', 'extra_repo', 'team_folder', 'host_task_program', 'watch_folder', 'loosen_folder')),
    name      TEXT    NOT NULL,
    host_path TEXT    NOT NULL,
    os        TEXT    NOT NULL CHECK (os IN ('windows', 'macos', 'linux')),
    PRIMARY KEY (team_id, kind, name)
) STRICT, WITHOUT ROWID;
