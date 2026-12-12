-- 0099 the tables that named their team only by its name in a text column get the team's id beside it: board_cards,
-- backlog_items (team and dispatched_team; a NULL team stays the person's own backlog), backlog_dispatches,
-- code_events, deliverable_teams (whose name is stored lower-cased), integration_calls, concierge_messages,
-- concierge_watches, run_records and script_tells. Reads go by the id from now on, so a team can be renamed; the name
-- column stays and is still written.
-- The backfill matches the name to teams.name in any letter case (teams.name is UNIQUE COLLATE NOCASE, so at most one
-- team matches, through its index). A value written as "Team/Member" matches by the part before the slash when the
-- whole value names no team. A name no team has keeps a NULL id; the core logs how many such rows each table has.
-- No foreign key: a deleted team's call history and run records keep its (never reused) id.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.

ALTER TABLE board_cards ADD COLUMN team_id INTEGER NULL;
ALTER TABLE backlog_items ADD COLUMN team_id INTEGER NULL;
ALTER TABLE backlog_items ADD COLUMN dispatched_team_id INTEGER NULL;
ALTER TABLE backlog_dispatches ADD COLUMN team_id INTEGER NULL;
ALTER TABLE code_events ADD COLUMN team_id INTEGER NULL;
ALTER TABLE deliverable_teams ADD COLUMN team_id INTEGER NULL;
ALTER TABLE integration_calls ADD COLUMN team_id INTEGER NULL;
ALTER TABLE concierge_messages ADD COLUMN team_id INTEGER NULL;
ALTER TABLE concierge_watches ADD COLUMN team_id INTEGER NULL;
ALTER TABLE run_records ADD COLUMN team_id INTEGER NULL;
ALTER TABLE script_tells ADD COLUMN team_id INTEGER NULL;

-- Each name once: the distinct names of every table, matched to their team. A real database has a handful of names and
-- many rows, so the rows below are filled from this small table by its primary key.
CREATE TEMP TABLE team_link_names (name TEXT PRIMARY KEY, team_id INTEGER NULL) WITHOUT ROWID;
INSERT OR IGNORE INTO temp.team_link_names (name)
    SELECT team FROM board_cards WHERE team IS NOT NULL
    UNION SELECT team FROM backlog_items WHERE team IS NOT NULL
    UNION SELECT dispatched_team FROM backlog_items WHERE dispatched_team IS NOT NULL
    UNION SELECT team FROM backlog_dispatches WHERE team IS NOT NULL
    UNION SELECT team FROM code_events WHERE team IS NOT NULL
    UNION SELECT team FROM deliverable_teams WHERE team IS NOT NULL
    UNION SELECT team FROM integration_calls WHERE team IS NOT NULL
    UNION SELECT team FROM concierge_messages WHERE team IS NOT NULL
    UNION SELECT team FROM concierge_watches WHERE team IS NOT NULL
    UNION SELECT team FROM run_records WHERE team IS NOT NULL
    UNION SELECT team FROM script_tells WHERE team IS NOT NULL;
UPDATE temp.team_link_names SET team_id = coalesce(
    (SELECT t.id FROM main.teams t WHERE t.name = team_link_names.name),
    (SELECT t.id FROM main.teams t WHERE instr(team_link_names.name, '/') > 1
        AND t.name = substr(team_link_names.name, 1, instr(team_link_names.name, '/') - 1)));

UPDATE board_cards SET team_id = (SELECT n.team_id FROM temp.team_link_names n WHERE n.name = board_cards.team)
    WHERE team IS NOT NULL;
UPDATE backlog_items SET team_id = (SELECT n.team_id FROM temp.team_link_names n WHERE n.name = backlog_items.team)
    WHERE team IS NOT NULL;
UPDATE backlog_items SET dispatched_team_id = (SELECT n.team_id FROM temp.team_link_names n WHERE n.name = backlog_items.dispatched_team)
    WHERE dispatched_team IS NOT NULL;
UPDATE backlog_dispatches SET team_id = (SELECT n.team_id FROM temp.team_link_names n WHERE n.name = backlog_dispatches.team)
    WHERE team IS NOT NULL;
UPDATE code_events SET team_id = (SELECT n.team_id FROM temp.team_link_names n WHERE n.name = code_events.team)
    WHERE team IS NOT NULL;
UPDATE deliverable_teams SET team_id = (SELECT n.team_id FROM temp.team_link_names n WHERE n.name = deliverable_teams.team)
    WHERE team IS NOT NULL;
UPDATE integration_calls SET team_id = (SELECT n.team_id FROM temp.team_link_names n WHERE n.name = integration_calls.team)
    WHERE team IS NOT NULL;
UPDATE concierge_messages SET team_id = (SELECT n.team_id FROM temp.team_link_names n WHERE n.name = concierge_messages.team)
    WHERE team IS NOT NULL;
UPDATE concierge_watches SET team_id = (SELECT n.team_id FROM temp.team_link_names n WHERE n.name = concierge_watches.team)
    WHERE team IS NOT NULL;
UPDATE run_records SET team_id = (SELECT n.team_id FROM temp.team_link_names n WHERE n.name = run_records.team)
    WHERE team IS NOT NULL;
UPDATE script_tells SET team_id = (SELECT n.team_id FROM temp.team_link_names n WHERE n.name = script_tells.team)
    WHERE team IS NOT NULL;

DROP TABLE temp.team_link_names;

-- The core's own inserts write the id. A row inserted with a name and no id (a statement written before this step) gets
-- the id of the team it names, so no insert leaves a linkable row unlinked; a row given its id keeps it.
CREATE TRIGGER tr_board_cards_team_id AFTER INSERT ON board_cards WHEN NEW.team_id IS NULL AND NEW.team IS NOT NULL
BEGIN UPDATE board_cards SET team_id = (SELECT id FROM teams WHERE name = NEW.team) WHERE id = NEW.id; END;
CREATE TRIGGER tr_backlog_items_team_id AFTER INSERT ON backlog_items
    WHEN (NEW.team_id IS NULL AND NEW.team IS NOT NULL) OR (NEW.dispatched_team_id IS NULL AND NEW.dispatched_team IS NOT NULL)
BEGIN UPDATE backlog_items SET team_id = coalesce(team_id, (SELECT id FROM teams WHERE name = NEW.team)),
    dispatched_team_id = coalesce(dispatched_team_id, (SELECT id FROM teams WHERE name = NEW.dispatched_team)) WHERE id = NEW.id; END;
CREATE TRIGGER tr_backlog_dispatches_team_id AFTER INSERT ON backlog_dispatches WHEN NEW.team_id IS NULL AND NEW.team IS NOT NULL
BEGIN UPDATE backlog_dispatches SET team_id = (SELECT id FROM teams WHERE name = NEW.team) WHERE id = NEW.id; END;
CREATE TRIGGER tr_code_events_team_id AFTER INSERT ON code_events WHEN NEW.team_id IS NULL AND NEW.team IS NOT NULL
BEGIN UPDATE code_events SET team_id = (SELECT id FROM teams WHERE name = NEW.team) WHERE id = NEW.id; END;
CREATE TRIGGER tr_deliverable_teams_team_id AFTER INSERT ON deliverable_teams WHEN NEW.team_id IS NULL AND NEW.team IS NOT NULL
BEGIN UPDATE deliverable_teams SET team_id = (SELECT id FROM teams WHERE name = NEW.team)
    WHERE team = NEW.team AND deliverable = NEW.deliverable; END;
CREATE TRIGGER tr_integration_calls_team_id AFTER INSERT ON integration_calls WHEN NEW.team_id IS NULL AND NEW.team IS NOT NULL
BEGIN UPDATE integration_calls SET team_id = (SELECT id FROM teams WHERE name = NEW.team) WHERE id = NEW.id; END;
CREATE TRIGGER tr_concierge_messages_team_id AFTER INSERT ON concierge_messages WHEN NEW.team_id IS NULL AND NEW.team IS NOT NULL
BEGIN UPDATE concierge_messages SET team_id = (SELECT id FROM teams WHERE name = NEW.team) WHERE id = NEW.id; END;
CREATE TRIGGER tr_concierge_watches_team_id AFTER INSERT ON concierge_watches WHEN NEW.team_id IS NULL AND NEW.team IS NOT NULL
BEGIN UPDATE concierge_watches SET team_id = (SELECT id FROM teams WHERE name = NEW.team) WHERE id = NEW.id; END;
CREATE TRIGGER tr_run_records_team_id AFTER INSERT ON run_records WHEN NEW.team_id IS NULL AND NEW.team IS NOT NULL
BEGIN UPDATE run_records SET team_id = (SELECT id FROM teams WHERE name = NEW.team) WHERE id = NEW.id; END;
CREATE TRIGGER tr_script_tells_team_id AFTER INSERT ON script_tells WHEN NEW.team_id IS NULL AND NEW.team IS NOT NULL
BEGIN UPDATE script_tells SET team_id = (SELECT id FROM teams WHERE name = NEW.team)
    WHERE run_id = NEW.run_id AND ordinal = NEW.ordinal; END;

-- The indexes that answered reads by the team's name answer them by its id now, under the same names; the reads by
-- id that had none get one.
DROP INDEX IF EXISTS ix_board_cards_lane_cleared;
CREATE INDEX ix_board_cards_lane_cleared ON board_cards(lane, cleared_at, updated_at, team_id);
DROP INDEX IF EXISTS ix_board_cards_team_member;
CREATE INDEX ix_board_cards_team_member ON board_cards(team_id, member COLLATE NOCASE, deliverable);
DROP INDEX IF EXISTS ix_code_events_team_at;
CREATE INDEX ix_code_events_team_at ON code_events(team_id, at);
DROP INDEX IF EXISTS ix_run_records_member;
CREATE INDEX ix_run_records_member ON run_records(team_id, member, id);
CREATE INDEX ix_deliverable_teams_team_id ON deliverable_teams(team_id, deliverable);
CREATE INDEX ix_integration_calls_team_id ON integration_calls(team_id, at);
