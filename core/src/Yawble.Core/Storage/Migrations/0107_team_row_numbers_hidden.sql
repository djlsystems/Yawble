-- 0107 per-team row numbers for the 30 kinds people never see: members, team_repos, team_extra_repos, team_folders,
-- team_network_allows, team_approvals, team_repo_hosts, team_repo_pull_requests, team_sync_conflicts, triggers, watches,
-- host_tasks, integration_asks, network_asks, email_send_policies, email_sends, tool_asks, folder_asks, script_uses,
-- script_proposals, code_events, integration_calls, concierge_watches (rows of one team), and skills, integration_rules,
-- integration_choices, mcp_rules, mcp_choices, api_rules, api_choices (rows of one team, or of no team: a row with no team
-- applies to every team and has no key).
-- Same shape as 0106: a number column and UNIQUE(team_id, number) on each table; every existing row keeps its number, the
-- row's rowid (its id where it has one: a table keyed by its team has the team's id, one keyed by a name or a pair has the
-- row's place); team_counters gets one row per team and kind (the kind is the table's name) with next_number = highest + 1
-- and legacy_below = next_number; an AFTER INSERT trigger takes the next number in the insert's own transaction, so a
-- rolled-back insert takes none and a number is never reused. A row with no team keeps NULL team_id and number = rowid
-- (rows already there) or NULL (new rows). A row written with INSERT OR REPLACE is a new row and takes a new number.
-- code_events, integration_calls and concierge_watches name their team in a text column and may have no team_id: it is
-- filled from the name (any letter case) here and by their trigger.
-- team_counters was made with a CHECK on six kinds; it is rebuilt without it so each new kind can be a counter.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.

CREATE TABLE team_counters_new (
    team_id      INTEGER NOT NULL REFERENCES teams(id) ON DELETE CASCADE,
    kind         TEXT    NOT NULL CHECK (length(kind) > 0),
    next_number  INTEGER NOT NULL CHECK (next_number >= 1),
    legacy_below INTEGER NOT NULL,
    PRIMARY KEY (team_id, kind)
) STRICT, WITHOUT ROWID;
INSERT INTO team_counters_new (team_id, kind, next_number, legacy_below) SELECT team_id, kind, next_number, legacy_below FROM team_counters;
PRAGMA legacy_alter_table = ON;
DROP TABLE team_counters;
ALTER TABLE team_counters_new RENAME TO team_counters;
PRAGMA legacy_alter_table = OFF;

ALTER TABLE members ADD COLUMN number INTEGER NULL;
ALTER TABLE team_repos ADD COLUMN number INTEGER NULL;
ALTER TABLE team_extra_repos ADD COLUMN number INTEGER NULL;
ALTER TABLE team_folders ADD COLUMN number INTEGER NULL;
ALTER TABLE team_network_allows ADD COLUMN number INTEGER NULL;
ALTER TABLE team_approvals ADD COLUMN number INTEGER NULL;
ALTER TABLE team_repo_hosts ADD COLUMN number INTEGER NULL;
ALTER TABLE team_repo_pull_requests ADD COLUMN number INTEGER NULL;
ALTER TABLE team_sync_conflicts ADD COLUMN number INTEGER NULL;
ALTER TABLE triggers ADD COLUMN number INTEGER NULL;
ALTER TABLE watches ADD COLUMN number INTEGER NULL;
ALTER TABLE host_tasks ADD COLUMN number INTEGER NULL;
ALTER TABLE integration_asks ADD COLUMN number INTEGER NULL;
ALTER TABLE network_asks ADD COLUMN number INTEGER NULL;
ALTER TABLE email_send_policies ADD COLUMN number INTEGER NULL;
ALTER TABLE email_sends ADD COLUMN number INTEGER NULL;
ALTER TABLE tool_asks ADD COLUMN number INTEGER NULL;
ALTER TABLE folder_asks ADD COLUMN number INTEGER NULL;
ALTER TABLE script_uses ADD COLUMN number INTEGER NULL;
ALTER TABLE script_proposals ADD COLUMN number INTEGER NULL;
ALTER TABLE code_events ADD COLUMN number INTEGER NULL;
ALTER TABLE integration_calls ADD COLUMN number INTEGER NULL;
ALTER TABLE concierge_watches ADD COLUMN number INTEGER NULL;
ALTER TABLE skills ADD COLUMN number INTEGER NULL;
ALTER TABLE integration_rules ADD COLUMN number INTEGER NULL;
ALTER TABLE integration_choices ADD COLUMN number INTEGER NULL;
ALTER TABLE mcp_rules ADD COLUMN number INTEGER NULL;
ALTER TABLE mcp_choices ADD COLUMN number INTEGER NULL;
ALTER TABLE api_rules ADD COLUMN number INTEGER NULL;
ALTER TABLE api_choices ADD COLUMN number INTEGER NULL;

-- Backfill: today's ids.
UPDATE code_events SET team_id = (SELECT x.id FROM teams x WHERE lower(x.name) = lower(code_events.team)) WHERE team_id IS NULL;
UPDATE concierge_watches SET team_id = (SELECT x.id FROM teams x WHERE lower(x.name) = lower(concierge_watches.team)) WHERE team_id IS NULL;
UPDATE integration_calls SET team_id = (SELECT x.id FROM teams x WHERE lower(x.name) = lower(integration_calls.team)) WHERE team_id IS NULL;
UPDATE members SET number = rowid;
UPDATE team_repos SET number = rowid;
UPDATE team_extra_repos SET number = rowid;
UPDATE team_folders SET number = rowid;
UPDATE team_network_allows SET number = rowid;
UPDATE team_approvals SET number = rowid;
UPDATE team_repo_hosts SET number = rowid;
UPDATE team_repo_pull_requests SET number = rowid;
UPDATE team_sync_conflicts SET number = rowid;
UPDATE triggers SET number = rowid;
UPDATE watches SET number = rowid;
UPDATE host_tasks SET number = rowid;
UPDATE integration_asks SET number = rowid;
UPDATE network_asks SET number = rowid;
UPDATE email_send_policies SET number = rowid;
UPDATE email_sends SET number = rowid;
UPDATE tool_asks SET number = rowid;
UPDATE folder_asks SET number = rowid;
UPDATE script_uses SET number = rowid;
UPDATE script_proposals SET number = rowid;
UPDATE code_events SET number = rowid;
UPDATE integration_calls SET number = rowid;
UPDATE concierge_watches SET number = rowid;
UPDATE skills SET number = rowid;
UPDATE integration_rules SET number = rowid;
UPDATE integration_choices SET number = rowid;
UPDATE mcp_rules SET number = rowid;
UPDATE mcp_choices SET number = rowid;
UPDATE api_rules SET number = rowid;
UPDATE api_choices SET number = rowid;

CREATE UNIQUE INDEX ux_members_team_number ON members(team_id, number);
CREATE UNIQUE INDEX ux_team_repos_team_number ON team_repos(team_id, number);
CREATE UNIQUE INDEX ux_team_extra_repos_team_number ON team_extra_repos(team_id, number);
CREATE UNIQUE INDEX ux_team_folders_team_number ON team_folders(team_id, number);
CREATE UNIQUE INDEX ux_team_network_allows_team_number ON team_network_allows(team_id, number);
CREATE UNIQUE INDEX ux_team_approvals_team_number ON team_approvals(team_id, number);
CREATE UNIQUE INDEX ux_team_repo_hosts_team_number ON team_repo_hosts(team_id, number);
CREATE UNIQUE INDEX ux_team_repo_pull_requests_team_number ON team_repo_pull_requests(team_id, number);
CREATE UNIQUE INDEX ux_team_sync_conflicts_team_number ON team_sync_conflicts(team_id, number);
CREATE UNIQUE INDEX ux_triggers_team_number ON triggers(team_id, number);
CREATE UNIQUE INDEX ux_watches_team_number ON watches(team_id, number);
CREATE UNIQUE INDEX ux_host_tasks_team_number ON host_tasks(team_id, number);
CREATE UNIQUE INDEX ux_integration_asks_team_number ON integration_asks(team_id, number);
CREATE UNIQUE INDEX ux_network_asks_team_number ON network_asks(team_id, number);
CREATE UNIQUE INDEX ux_email_send_policies_team_number ON email_send_policies(team_id, number);
CREATE UNIQUE INDEX ux_email_sends_team_number ON email_sends(team_id, number);
CREATE UNIQUE INDEX ux_tool_asks_team_number ON tool_asks(team_id, number);
CREATE UNIQUE INDEX ux_folder_asks_team_number ON folder_asks(team_id, number);
CREATE UNIQUE INDEX ux_script_uses_team_number ON script_uses(team_id, number);
CREATE UNIQUE INDEX ux_script_proposals_team_number ON script_proposals(team_id, number);
CREATE UNIQUE INDEX ux_code_events_team_number ON code_events(team_id, number);
CREATE UNIQUE INDEX ux_integration_calls_team_number ON integration_calls(team_id, number);
CREATE UNIQUE INDEX ux_concierge_watches_team_number ON concierge_watches(team_id, number);
CREATE UNIQUE INDEX ux_skills_team_number ON skills(team_id, number);
CREATE UNIQUE INDEX ux_integration_rules_team_number ON integration_rules(team_id, number);
CREATE UNIQUE INDEX ux_integration_choices_team_number ON integration_choices(team_id, number);
CREATE UNIQUE INDEX ux_mcp_rules_team_number ON mcp_rules(team_id, number);
CREATE UNIQUE INDEX ux_mcp_choices_team_number ON mcp_choices(team_id, number);
CREATE UNIQUE INDEX ux_api_rules_team_number ON api_rules(team_id, number);
CREATE UNIQUE INDEX ux_api_choices_team_number ON api_choices(team_id, number);

-- One counter per team and kind: the highest number plus one (1 for a kind with no rows).
INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
SELECT x.id, 'members', coalesce((SELECT max(number) FROM members r WHERE r.team_id = x.id), 0) + 1, 0 FROM teams x;
INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
SELECT x.id, 'team_repos', coalesce((SELECT max(number) FROM team_repos r WHERE r.team_id = x.id), 0) + 1, 0 FROM teams x;
INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
SELECT x.id, 'team_extra_repos', coalesce((SELECT max(number) FROM team_extra_repos r WHERE r.team_id = x.id), 0) + 1, 0 FROM teams x;
INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
SELECT x.id, 'team_folders', coalesce((SELECT max(number) FROM team_folders r WHERE r.team_id = x.id), 0) + 1, 0 FROM teams x;
INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
SELECT x.id, 'team_network_allows', coalesce((SELECT max(number) FROM team_network_allows r WHERE r.team_id = x.id), 0) + 1, 0 FROM teams x;
INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
SELECT x.id, 'team_approvals', coalesce((SELECT max(number) FROM team_approvals r WHERE r.team_id = x.id), 0) + 1, 0 FROM teams x;
INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
SELECT x.id, 'team_repo_hosts', coalesce((SELECT max(number) FROM team_repo_hosts r WHERE r.team_id = x.id), 0) + 1, 0 FROM teams x;
INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
SELECT x.id, 'team_repo_pull_requests', coalesce((SELECT max(number) FROM team_repo_pull_requests r WHERE r.team_id = x.id), 0) + 1, 0 FROM teams x;
INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
SELECT x.id, 'team_sync_conflicts', coalesce((SELECT max(number) FROM team_sync_conflicts r WHERE r.team_id = x.id), 0) + 1, 0 FROM teams x;
INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
SELECT x.id, 'triggers', coalesce((SELECT max(number) FROM triggers r WHERE r.team_id = x.id), 0) + 1, 0 FROM teams x;
INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
SELECT x.id, 'watches', coalesce((SELECT max(number) FROM watches r WHERE r.team_id = x.id), 0) + 1, 0 FROM teams x;
INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
SELECT x.id, 'host_tasks', coalesce((SELECT max(number) FROM host_tasks r WHERE r.team_id = x.id), 0) + 1, 0 FROM teams x;
INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
SELECT x.id, 'integration_asks', coalesce((SELECT max(number) FROM integration_asks r WHERE r.team_id = x.id), 0) + 1, 0 FROM teams x;
INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
SELECT x.id, 'network_asks', coalesce((SELECT max(number) FROM network_asks r WHERE r.team_id = x.id), 0) + 1, 0 FROM teams x;
INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
SELECT x.id, 'email_send_policies', coalesce((SELECT max(number) FROM email_send_policies r WHERE r.team_id = x.id), 0) + 1, 0 FROM teams x;
INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
SELECT x.id, 'email_sends', coalesce((SELECT max(number) FROM email_sends r WHERE r.team_id = x.id), 0) + 1, 0 FROM teams x;
INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
SELECT x.id, 'tool_asks', coalesce((SELECT max(number) FROM tool_asks r WHERE r.team_id = x.id), 0) + 1, 0 FROM teams x;
INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
SELECT x.id, 'folder_asks', coalesce((SELECT max(number) FROM folder_asks r WHERE r.team_id = x.id), 0) + 1, 0 FROM teams x;
INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
SELECT x.id, 'script_uses', coalesce((SELECT max(number) FROM script_uses r WHERE r.team_id = x.id), 0) + 1, 0 FROM teams x;
INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
SELECT x.id, 'script_proposals', coalesce((SELECT max(number) FROM script_proposals r WHERE r.team_id = x.id), 0) + 1, 0 FROM teams x;
INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
SELECT x.id, 'code_events', coalesce((SELECT max(number) FROM code_events r WHERE r.team_id = x.id), 0) + 1, 0 FROM teams x;
INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
SELECT x.id, 'integration_calls', coalesce((SELECT max(number) FROM integration_calls r WHERE r.team_id = x.id), 0) + 1, 0 FROM teams x;
INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
SELECT x.id, 'concierge_watches', coalesce((SELECT max(number) FROM concierge_watches r WHERE r.team_id = x.id), 0) + 1, 0 FROM teams x;
INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
SELECT x.id, 'skills', coalesce((SELECT max(number) FROM skills r WHERE r.team_id = x.id), 0) + 1, 0 FROM teams x;
INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
SELECT x.id, 'integration_rules', coalesce((SELECT max(number) FROM integration_rules r WHERE r.team_id = x.id), 0) + 1, 0 FROM teams x;
INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
SELECT x.id, 'integration_choices', coalesce((SELECT max(number) FROM integration_choices r WHERE r.team_id = x.id), 0) + 1, 0 FROM teams x;
INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
SELECT x.id, 'mcp_rules', coalesce((SELECT max(number) FROM mcp_rules r WHERE r.team_id = x.id), 0) + 1, 0 FROM teams x;
INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
SELECT x.id, 'mcp_choices', coalesce((SELECT max(number) FROM mcp_choices r WHERE r.team_id = x.id), 0) + 1, 0 FROM teams x;
INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
SELECT x.id, 'api_rules', coalesce((SELECT max(number) FROM api_rules r WHERE r.team_id = x.id), 0) + 1, 0 FROM teams x;
INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
SELECT x.id, 'api_choices', coalesce((SELECT max(number) FROM api_choices r WHERE r.team_id = x.id), 0) + 1, 0 FROM teams x;
UPDATE team_counters SET legacy_below = next_number WHERE legacy_below = 0;

-- Taking a number, in each trigger: (1) the row's team where it is named by text, (2) the team's counter if it has none yet,
-- (3) add 1 to next_number (only for a row that has a team and no number), (4) write the number just taken to the row.

CREATE TRIGGER tr_members_number AFTER INSERT ON members
BEGIN
    INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
        SELECT team_id, 'members', 1, 1 FROM members WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL ON CONFLICT DO NOTHING;
    UPDATE team_counters SET next_number = next_number + 1
        WHERE kind = 'members' AND team_id = (SELECT team_id FROM members WHERE rowid = NEW.rowid AND number IS NULL);
    UPDATE members SET number = (SELECT c.next_number - 1 FROM team_counters c WHERE c.kind = 'members' AND c.team_id = members.team_id)
        WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL;
END;

CREATE TRIGGER tr_team_repos_number AFTER INSERT ON team_repos
BEGIN
    INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
        SELECT team_id, 'team_repos', 1, 1 FROM team_repos WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL ON CONFLICT DO NOTHING;
    UPDATE team_counters SET next_number = next_number + 1
        WHERE kind = 'team_repos' AND team_id = (SELECT team_id FROM team_repos WHERE rowid = NEW.rowid AND number IS NULL);
    UPDATE team_repos SET number = (SELECT c.next_number - 1 FROM team_counters c WHERE c.kind = 'team_repos' AND c.team_id = team_repos.team_id)
        WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL;
END;

CREATE TRIGGER tr_team_extra_repos_number AFTER INSERT ON team_extra_repos
BEGIN
    INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
        SELECT team_id, 'team_extra_repos', 1, 1 FROM team_extra_repos WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL ON CONFLICT DO NOTHING;
    UPDATE team_counters SET next_number = next_number + 1
        WHERE kind = 'team_extra_repos' AND team_id = (SELECT team_id FROM team_extra_repos WHERE rowid = NEW.rowid AND number IS NULL);
    UPDATE team_extra_repos SET number = (SELECT c.next_number - 1 FROM team_counters c WHERE c.kind = 'team_extra_repos' AND c.team_id = team_extra_repos.team_id)
        WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL;
END;

CREATE TRIGGER tr_team_folders_number AFTER INSERT ON team_folders
BEGIN
    INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
        SELECT team_id, 'team_folders', 1, 1 FROM team_folders WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL ON CONFLICT DO NOTHING;
    UPDATE team_counters SET next_number = next_number + 1
        WHERE kind = 'team_folders' AND team_id = (SELECT team_id FROM team_folders WHERE rowid = NEW.rowid AND number IS NULL);
    UPDATE team_folders SET number = (SELECT c.next_number - 1 FROM team_counters c WHERE c.kind = 'team_folders' AND c.team_id = team_folders.team_id)
        WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL;
END;

CREATE TRIGGER tr_team_network_allows_number AFTER INSERT ON team_network_allows
BEGIN
    INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
        SELECT team_id, 'team_network_allows', 1, 1 FROM team_network_allows WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL ON CONFLICT DO NOTHING;
    UPDATE team_counters SET next_number = next_number + 1
        WHERE kind = 'team_network_allows' AND team_id = (SELECT team_id FROM team_network_allows WHERE rowid = NEW.rowid AND number IS NULL);
    UPDATE team_network_allows SET number = (SELECT c.next_number - 1 FROM team_counters c WHERE c.kind = 'team_network_allows' AND c.team_id = team_network_allows.team_id)
        WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL;
END;

CREATE TRIGGER tr_team_approvals_number AFTER INSERT ON team_approvals
BEGIN
    INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
        SELECT team_id, 'team_approvals', 1, 1 FROM team_approvals WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL ON CONFLICT DO NOTHING;
    UPDATE team_counters SET next_number = next_number + 1
        WHERE kind = 'team_approvals' AND team_id = (SELECT team_id FROM team_approvals WHERE rowid = NEW.rowid AND number IS NULL);
    UPDATE team_approvals SET number = (SELECT c.next_number - 1 FROM team_counters c WHERE c.kind = 'team_approvals' AND c.team_id = team_approvals.team_id)
        WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL;
END;

CREATE TRIGGER tr_team_repo_hosts_number AFTER INSERT ON team_repo_hosts
BEGIN
    INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
        SELECT team_id, 'team_repo_hosts', 1, 1 FROM team_repo_hosts WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL ON CONFLICT DO NOTHING;
    UPDATE team_counters SET next_number = next_number + 1
        WHERE kind = 'team_repo_hosts' AND team_id = (SELECT team_id FROM team_repo_hosts WHERE rowid = NEW.rowid AND number IS NULL);
    UPDATE team_repo_hosts SET number = (SELECT c.next_number - 1 FROM team_counters c WHERE c.kind = 'team_repo_hosts' AND c.team_id = team_repo_hosts.team_id)
        WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL;
END;

CREATE TRIGGER tr_team_repo_pull_requests_number AFTER INSERT ON team_repo_pull_requests
BEGIN
    INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
        SELECT team_id, 'team_repo_pull_requests', 1, 1 FROM team_repo_pull_requests WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL ON CONFLICT DO NOTHING;
    UPDATE team_counters SET next_number = next_number + 1
        WHERE kind = 'team_repo_pull_requests' AND team_id = (SELECT team_id FROM team_repo_pull_requests WHERE rowid = NEW.rowid AND number IS NULL);
    UPDATE team_repo_pull_requests SET number = (SELECT c.next_number - 1 FROM team_counters c WHERE c.kind = 'team_repo_pull_requests' AND c.team_id = team_repo_pull_requests.team_id)
        WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL;
END;

CREATE TRIGGER tr_team_sync_conflicts_number AFTER INSERT ON team_sync_conflicts
BEGIN
    INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
        SELECT team_id, 'team_sync_conflicts', 1, 1 FROM team_sync_conflicts WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL ON CONFLICT DO NOTHING;
    UPDATE team_counters SET next_number = next_number + 1
        WHERE kind = 'team_sync_conflicts' AND team_id = (SELECT team_id FROM team_sync_conflicts WHERE rowid = NEW.rowid AND number IS NULL);
    UPDATE team_sync_conflicts SET number = (SELECT c.next_number - 1 FROM team_counters c WHERE c.kind = 'team_sync_conflicts' AND c.team_id = team_sync_conflicts.team_id)
        WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL;
END;

CREATE TRIGGER tr_triggers_number AFTER INSERT ON triggers
BEGIN
    INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
        SELECT team_id, 'triggers', 1, 1 FROM triggers WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL ON CONFLICT DO NOTHING;
    UPDATE team_counters SET next_number = next_number + 1
        WHERE kind = 'triggers' AND team_id = (SELECT team_id FROM triggers WHERE rowid = NEW.rowid AND number IS NULL);
    UPDATE triggers SET number = (SELECT c.next_number - 1 FROM team_counters c WHERE c.kind = 'triggers' AND c.team_id = triggers.team_id)
        WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL;
END;

CREATE TRIGGER tr_watches_number AFTER INSERT ON watches
BEGIN
    INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
        SELECT team_id, 'watches', 1, 1 FROM watches WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL ON CONFLICT DO NOTHING;
    UPDATE team_counters SET next_number = next_number + 1
        WHERE kind = 'watches' AND team_id = (SELECT team_id FROM watches WHERE rowid = NEW.rowid AND number IS NULL);
    UPDATE watches SET number = (SELECT c.next_number - 1 FROM team_counters c WHERE c.kind = 'watches' AND c.team_id = watches.team_id)
        WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL;
END;

CREATE TRIGGER tr_host_tasks_number AFTER INSERT ON host_tasks
BEGIN
    INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
        SELECT team_id, 'host_tasks', 1, 1 FROM host_tasks WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL ON CONFLICT DO NOTHING;
    UPDATE team_counters SET next_number = next_number + 1
        WHERE kind = 'host_tasks' AND team_id = (SELECT team_id FROM host_tasks WHERE rowid = NEW.rowid AND number IS NULL);
    UPDATE host_tasks SET number = (SELECT c.next_number - 1 FROM team_counters c WHERE c.kind = 'host_tasks' AND c.team_id = host_tasks.team_id)
        WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL;
END;

CREATE TRIGGER tr_integration_asks_number AFTER INSERT ON integration_asks
BEGIN
    INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
        SELECT team_id, 'integration_asks', 1, 1 FROM integration_asks WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL ON CONFLICT DO NOTHING;
    UPDATE team_counters SET next_number = next_number + 1
        WHERE kind = 'integration_asks' AND team_id = (SELECT team_id FROM integration_asks WHERE rowid = NEW.rowid AND number IS NULL);
    UPDATE integration_asks SET number = (SELECT c.next_number - 1 FROM team_counters c WHERE c.kind = 'integration_asks' AND c.team_id = integration_asks.team_id)
        WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL;
END;

CREATE TRIGGER tr_network_asks_number AFTER INSERT ON network_asks
BEGIN
    INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
        SELECT team_id, 'network_asks', 1, 1 FROM network_asks WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL ON CONFLICT DO NOTHING;
    UPDATE team_counters SET next_number = next_number + 1
        WHERE kind = 'network_asks' AND team_id = (SELECT team_id FROM network_asks WHERE rowid = NEW.rowid AND number IS NULL);
    UPDATE network_asks SET number = (SELECT c.next_number - 1 FROM team_counters c WHERE c.kind = 'network_asks' AND c.team_id = network_asks.team_id)
        WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL;
END;

CREATE TRIGGER tr_email_send_policies_number AFTER INSERT ON email_send_policies
BEGIN
    INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
        SELECT team_id, 'email_send_policies', 1, 1 FROM email_send_policies WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL ON CONFLICT DO NOTHING;
    UPDATE team_counters SET next_number = next_number + 1
        WHERE kind = 'email_send_policies' AND team_id = (SELECT team_id FROM email_send_policies WHERE rowid = NEW.rowid AND number IS NULL);
    UPDATE email_send_policies SET number = (SELECT c.next_number - 1 FROM team_counters c WHERE c.kind = 'email_send_policies' AND c.team_id = email_send_policies.team_id)
        WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL;
END;

CREATE TRIGGER tr_email_sends_number AFTER INSERT ON email_sends
BEGIN
    INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
        SELECT team_id, 'email_sends', 1, 1 FROM email_sends WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL ON CONFLICT DO NOTHING;
    UPDATE team_counters SET next_number = next_number + 1
        WHERE kind = 'email_sends' AND team_id = (SELECT team_id FROM email_sends WHERE rowid = NEW.rowid AND number IS NULL);
    UPDATE email_sends SET number = (SELECT c.next_number - 1 FROM team_counters c WHERE c.kind = 'email_sends' AND c.team_id = email_sends.team_id)
        WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL;
END;

CREATE TRIGGER tr_tool_asks_number AFTER INSERT ON tool_asks
BEGIN
    INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
        SELECT team_id, 'tool_asks', 1, 1 FROM tool_asks WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL ON CONFLICT DO NOTHING;
    UPDATE team_counters SET next_number = next_number + 1
        WHERE kind = 'tool_asks' AND team_id = (SELECT team_id FROM tool_asks WHERE rowid = NEW.rowid AND number IS NULL);
    UPDATE tool_asks SET number = (SELECT c.next_number - 1 FROM team_counters c WHERE c.kind = 'tool_asks' AND c.team_id = tool_asks.team_id)
        WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL;
END;

CREATE TRIGGER tr_folder_asks_number AFTER INSERT ON folder_asks
BEGIN
    INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
        SELECT team_id, 'folder_asks', 1, 1 FROM folder_asks WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL ON CONFLICT DO NOTHING;
    UPDATE team_counters SET next_number = next_number + 1
        WHERE kind = 'folder_asks' AND team_id = (SELECT team_id FROM folder_asks WHERE rowid = NEW.rowid AND number IS NULL);
    UPDATE folder_asks SET number = (SELECT c.next_number - 1 FROM team_counters c WHERE c.kind = 'folder_asks' AND c.team_id = folder_asks.team_id)
        WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL;
END;

CREATE TRIGGER tr_script_uses_number AFTER INSERT ON script_uses
BEGIN
    INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
        SELECT team_id, 'script_uses', 1, 1 FROM script_uses WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL ON CONFLICT DO NOTHING;
    UPDATE team_counters SET next_number = next_number + 1
        WHERE kind = 'script_uses' AND team_id = (SELECT team_id FROM script_uses WHERE rowid = NEW.rowid AND number IS NULL);
    UPDATE script_uses SET number = (SELECT c.next_number - 1 FROM team_counters c WHERE c.kind = 'script_uses' AND c.team_id = script_uses.team_id)
        WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL;
END;

CREATE TRIGGER tr_script_proposals_number AFTER INSERT ON script_proposals
BEGIN
    INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
        SELECT team_id, 'script_proposals', 1, 1 FROM script_proposals WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL ON CONFLICT DO NOTHING;
    UPDATE team_counters SET next_number = next_number + 1
        WHERE kind = 'script_proposals' AND team_id = (SELECT team_id FROM script_proposals WHERE rowid = NEW.rowid AND number IS NULL);
    UPDATE script_proposals SET number = (SELECT c.next_number - 1 FROM team_counters c WHERE c.kind = 'script_proposals' AND c.team_id = script_proposals.team_id)
        WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL;
END;

CREATE TRIGGER tr_code_events_number AFTER INSERT ON code_events
BEGIN
    UPDATE code_events SET team_id = coalesce(team_id, (SELECT x.id FROM teams x WHERE lower(x.name) = lower(NEW.team))) WHERE rowid = NEW.rowid;
    INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
        SELECT team_id, 'code_events', 1, 1 FROM code_events WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL ON CONFLICT DO NOTHING;
    UPDATE team_counters SET next_number = next_number + 1
        WHERE kind = 'code_events' AND team_id = (SELECT team_id FROM code_events WHERE rowid = NEW.rowid AND number IS NULL);
    UPDATE code_events SET number = (SELECT c.next_number - 1 FROM team_counters c WHERE c.kind = 'code_events' AND c.team_id = code_events.team_id)
        WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL;
END;

CREATE TRIGGER tr_integration_calls_number AFTER INSERT ON integration_calls
BEGIN
    UPDATE integration_calls SET team_id = coalesce(team_id, (SELECT x.id FROM teams x WHERE lower(x.name) = lower(NEW.team))) WHERE rowid = NEW.rowid;
    INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
        SELECT team_id, 'integration_calls', 1, 1 FROM integration_calls WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL ON CONFLICT DO NOTHING;
    UPDATE team_counters SET next_number = next_number + 1
        WHERE kind = 'integration_calls' AND team_id = (SELECT team_id FROM integration_calls WHERE rowid = NEW.rowid AND number IS NULL);
    UPDATE integration_calls SET number = (SELECT c.next_number - 1 FROM team_counters c WHERE c.kind = 'integration_calls' AND c.team_id = integration_calls.team_id)
        WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL;
END;

CREATE TRIGGER tr_concierge_watches_number AFTER INSERT ON concierge_watches
BEGIN
    UPDATE concierge_watches SET team_id = coalesce(team_id, (SELECT x.id FROM teams x WHERE lower(x.name) = lower(NEW.team))) WHERE rowid = NEW.rowid;
    INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
        SELECT team_id, 'concierge_watches', 1, 1 FROM concierge_watches WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL ON CONFLICT DO NOTHING;
    UPDATE team_counters SET next_number = next_number + 1
        WHERE kind = 'concierge_watches' AND team_id = (SELECT team_id FROM concierge_watches WHERE rowid = NEW.rowid AND number IS NULL);
    UPDATE concierge_watches SET number = (SELECT c.next_number - 1 FROM team_counters c WHERE c.kind = 'concierge_watches' AND c.team_id = concierge_watches.team_id)
        WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL;
END;

CREATE TRIGGER tr_skills_number AFTER INSERT ON skills
BEGIN
    INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
        SELECT team_id, 'skills', 1, 1 FROM skills WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL ON CONFLICT DO NOTHING;
    UPDATE team_counters SET next_number = next_number + 1
        WHERE kind = 'skills' AND team_id = (SELECT team_id FROM skills WHERE rowid = NEW.rowid AND number IS NULL);
    UPDATE skills SET number = (SELECT c.next_number - 1 FROM team_counters c WHERE c.kind = 'skills' AND c.team_id = skills.team_id)
        WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL;
END;

CREATE TRIGGER tr_integration_rules_number AFTER INSERT ON integration_rules
BEGIN
    INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
        SELECT team_id, 'integration_rules', 1, 1 FROM integration_rules WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL ON CONFLICT DO NOTHING;
    UPDATE team_counters SET next_number = next_number + 1
        WHERE kind = 'integration_rules' AND team_id = (SELECT team_id FROM integration_rules WHERE rowid = NEW.rowid AND number IS NULL);
    UPDATE integration_rules SET number = (SELECT c.next_number - 1 FROM team_counters c WHERE c.kind = 'integration_rules' AND c.team_id = integration_rules.team_id)
        WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL;
END;

CREATE TRIGGER tr_integration_choices_number AFTER INSERT ON integration_choices
BEGIN
    INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
        SELECT team_id, 'integration_choices', 1, 1 FROM integration_choices WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL ON CONFLICT DO NOTHING;
    UPDATE team_counters SET next_number = next_number + 1
        WHERE kind = 'integration_choices' AND team_id = (SELECT team_id FROM integration_choices WHERE rowid = NEW.rowid AND number IS NULL);
    UPDATE integration_choices SET number = (SELECT c.next_number - 1 FROM team_counters c WHERE c.kind = 'integration_choices' AND c.team_id = integration_choices.team_id)
        WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL;
END;

CREATE TRIGGER tr_mcp_rules_number AFTER INSERT ON mcp_rules
BEGIN
    INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
        SELECT team_id, 'mcp_rules', 1, 1 FROM mcp_rules WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL ON CONFLICT DO NOTHING;
    UPDATE team_counters SET next_number = next_number + 1
        WHERE kind = 'mcp_rules' AND team_id = (SELECT team_id FROM mcp_rules WHERE rowid = NEW.rowid AND number IS NULL);
    UPDATE mcp_rules SET number = (SELECT c.next_number - 1 FROM team_counters c WHERE c.kind = 'mcp_rules' AND c.team_id = mcp_rules.team_id)
        WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL;
END;

CREATE TRIGGER tr_mcp_choices_number AFTER INSERT ON mcp_choices
BEGIN
    INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
        SELECT team_id, 'mcp_choices', 1, 1 FROM mcp_choices WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL ON CONFLICT DO NOTHING;
    UPDATE team_counters SET next_number = next_number + 1
        WHERE kind = 'mcp_choices' AND team_id = (SELECT team_id FROM mcp_choices WHERE rowid = NEW.rowid AND number IS NULL);
    UPDATE mcp_choices SET number = (SELECT c.next_number - 1 FROM team_counters c WHERE c.kind = 'mcp_choices' AND c.team_id = mcp_choices.team_id)
        WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL;
END;

CREATE TRIGGER tr_api_rules_number AFTER INSERT ON api_rules
BEGIN
    INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
        SELECT team_id, 'api_rules', 1, 1 FROM api_rules WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL ON CONFLICT DO NOTHING;
    UPDATE team_counters SET next_number = next_number + 1
        WHERE kind = 'api_rules' AND team_id = (SELECT team_id FROM api_rules WHERE rowid = NEW.rowid AND number IS NULL);
    UPDATE api_rules SET number = (SELECT c.next_number - 1 FROM team_counters c WHERE c.kind = 'api_rules' AND c.team_id = api_rules.team_id)
        WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL;
END;

CREATE TRIGGER tr_api_choices_number AFTER INSERT ON api_choices
BEGIN
    INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
        SELECT team_id, 'api_choices', 1, 1 FROM api_choices WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL ON CONFLICT DO NOTHING;
    UPDATE team_counters SET next_number = next_number + 1
        WHERE kind = 'api_choices' AND team_id = (SELECT team_id FROM api_choices WHERE rowid = NEW.rowid AND number IS NULL);
    UPDATE api_choices SET number = (SELECT c.next_number - 1 FROM team_counters c WHERE c.kind = 'api_choices' AND c.team_id = api_choices.team_id)
        WHERE rowid = NEW.rowid AND team_id IS NOT NULL AND number IS NULL;
END;
