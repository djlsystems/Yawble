-- 0124 the name a team's scripts use for an API or a mailbox that a team move had to rename ("Twilio" is "Twilio (2)" here), so the scripts
-- keep working. One row for each renamed entry, written only by the move's creation. The resolver is a later step.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
--
-- kind: 'api' (an API or a website) or 'email'. target_id is the id in apis or email_integrations. When the target is deleted the row is
-- kept with target_id NULL and removed 1 (set by the triggers below): the resolver then refuses and never falls back to another entry
-- of the same name. Deleted with its team. The rows are not carried when a team is exported or copied: an entry is exported under its alias.
CREATE TABLE integration_aliases (
    id         INTEGER PRIMARY KEY AUTOINCREMENT,
    team_id    INTEGER NOT NULL REFERENCES teams(id) ON DELETE CASCADE,
    alias      TEXT    NOT NULL COLLATE NOCASE,
    kind       TEXT    NOT NULL CHECK (kind IN ('api', 'email')),
    target_id  INTEGER NULL,
    removed    INTEGER NOT NULL DEFAULT 0 CHECK (removed IN (0, 1)),
    created_at TEXT    NOT NULL
) STRICT;
CREATE UNIQUE INDEX ux_integration_aliases ON integration_aliases (team_id, alias, kind);
CREATE INDEX ix_integration_aliases_target ON integration_aliases (kind, target_id);

CREATE TRIGGER trg_integration_aliases_api_gone AFTER DELETE ON apis
BEGIN
    UPDATE integration_aliases SET target_id = NULL, removed = 1 WHERE kind = 'api' AND target_id = OLD.id;
END;

CREATE TRIGGER trg_integration_aliases_email_gone AFTER DELETE ON email_integrations
BEGIN
    UPDATE integration_aliases SET target_id = NULL, removed = 1 WHERE kind = 'email' AND target_id = OLD.id;
END;
