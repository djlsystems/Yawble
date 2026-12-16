-- 0106 per-team row numbers for the six kinds people quote: cards (board_cards), deliverables (deliverable_heads), bus runs
-- (runs), messages, host-task runs (host_task_runs) and script runs (script_runs).
-- Each gets team_id (where it had none) and number, with UNIQUE(team_id, number). Every existing row keeps its number: the
-- row's id (a message's seq, a deliverable's first message seq). team_counters holds each team's next number per kind:
-- next_number is the highest number plus one, legacy_below is next_number as it was here (numbers below it were issued by
-- the computer-wide counters). number_aliases is where a number that ever has to change keeps the old one resolving; this
-- step writes none.
-- A new row takes its number in its own insert's transaction: an AFTER INSERT trigger reads next_number, writes it to the
-- row and adds 1, so a rolled-back insert takes none and a number is never reused, whatever code inserts the row.
-- A row of no team (a message that names none, a card whose team is gone) has team_id NULL and keeps number = id (rows
-- already there) or NULL (new rows); UNIQUE ignores NULL team_ids.
-- messages.team_id: the team of the source ("team/member": the part before the first '/', any letter case, as
-- deliverable_teams reads it and as the board splits it); else, for an agent.instruction.<team>/<member> type, the
-- addressee's team. deliverable_heads.team_id: the team of the deliverable's first message that has one. runs.team_id:
-- the member's. script_runs.team_id: the use's.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.

CREATE TABLE team_counters (
    team_id      INTEGER NOT NULL REFERENCES teams(id) ON DELETE CASCADE,
    kind         TEXT    NOT NULL CHECK (kind IN ('card', 'deliverable', 'run', 'message', 'host_task_run', 'script_run')),
    next_number  INTEGER NOT NULL CHECK (next_number >= 1),
    legacy_below INTEGER NOT NULL,
    PRIMARY KEY (team_id, kind)
) STRICT, WITHOUT ROWID;

CREATE TABLE number_aliases (
    team_id    INTEGER NOT NULL REFERENCES teams(id) ON DELETE CASCADE,
    kind       TEXT    NOT NULL,
    old_number INTEGER NOT NULL,
    number     INTEGER NOT NULL,
    PRIMARY KEY (team_id, kind, old_number)
) STRICT, WITHOUT ROWID;

ALTER TABLE board_cards ADD COLUMN number INTEGER NULL;
ALTER TABLE deliverable_heads ADD COLUMN team_id INTEGER NULL;
ALTER TABLE deliverable_heads ADD COLUMN number INTEGER NULL;
ALTER TABLE runs ADD COLUMN team_id INTEGER NULL;
ALTER TABLE runs ADD COLUMN number INTEGER NULL;
ALTER TABLE messages ADD COLUMN team_id INTEGER NULL;
ALTER TABLE messages ADD COLUMN number INTEGER NULL;
ALTER TABLE host_task_runs ADD COLUMN number INTEGER NULL;
ALTER TABLE script_runs ADD COLUMN team_id INTEGER NULL;
ALTER TABLE script_runs ADD COLUMN number INTEGER NULL;

-- Backfill: today's ids.
UPDATE board_cards SET number = id;
UPDATE runs SET team_id = (SELECT m.team_id FROM members m WHERE m.id = runs.member_id), number = id;
UPDATE host_task_runs SET number = id;
UPDATE script_runs SET team_id = (SELECT u.team_id FROM script_uses u WHERE u.id = script_runs.use_id), number = id;

UPDATE messages SET number = seq, team_id = coalesce(
    (SELECT t.id FROM teams t WHERE instr(messages.source, '/') > 1
        AND t.name = substr(messages.source, 1, instr(messages.source, '/') - 1)),
    (SELECT t.id FROM teams t WHERE messages.type LIKE 'agent.instruction.%' AND instr(substr(messages.type, 19), '/') > 1
        AND t.name = substr(substr(messages.type, 19), 1, instr(substr(messages.type, 19), '/') - 1)));

CREATE INDEX ix_messages_team_id_tmp ON messages(correlation_id, team_id) WHERE team_id IS NOT NULL;
UPDATE deliverable_heads SET number = id, team_id =
    (SELECT m.team_id FROM messages m WHERE m.correlation_id = deliverable_heads.id AND m.team_id IS NOT NULL ORDER BY m.seq LIMIT 1);
DROP INDEX ix_messages_team_id_tmp;

CREATE UNIQUE INDEX ux_board_cards_team_number ON board_cards(team_id, number);
CREATE UNIQUE INDEX ux_deliverable_heads_team_number ON deliverable_heads(team_id, number);
CREATE UNIQUE INDEX ux_runs_team_number ON runs(team_id, number);
CREATE UNIQUE INDEX ux_messages_team_number ON messages(team_id, number);
CREATE UNIQUE INDEX ux_host_task_runs_team_number ON host_task_runs(team_id, number);
CREATE UNIQUE INDEX ux_script_runs_team_number ON script_runs(team_id, number);

-- One counter per team and kind: the highest number plus one (1 for a kind with no rows).
INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
SELECT t.id, 'card', coalesce((SELECT max(number) FROM board_cards x WHERE x.team_id = t.id), 0) + 1, 0 FROM teams t;
INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
SELECT t.id, 'deliverable', coalesce((SELECT max(number) FROM deliverable_heads x WHERE x.team_id = t.id), 0) + 1, 0 FROM teams t;
INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
SELECT t.id, 'run', coalesce((SELECT max(number) FROM runs x WHERE x.team_id = t.id), 0) + 1, 0 FROM teams t;
INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
SELECT t.id, 'message', coalesce((SELECT max(number) FROM messages x WHERE x.team_id = t.id), 0) + 1, 0 FROM teams t;
INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
SELECT t.id, 'host_task_run', coalesce((SELECT max(number) FROM host_task_runs x WHERE x.team_id = t.id), 0) + 1, 0 FROM teams t;
INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
SELECT t.id, 'script_run', coalesce((SELECT max(number) FROM script_runs x WHERE x.team_id = t.id), 0) + 1, 0 FROM teams t;
UPDATE team_counters SET legacy_below = next_number;

-- Taking a number, in each trigger: (1) the row's team, (2) the team's counter if it has none yet, (3) add 1 to
-- next_number (only for a row that has a team and no number), (4) write the number just taken (next_number - 1) to the row.

CREATE TRIGGER tr_board_cards_number AFTER INSERT ON board_cards
BEGIN
    UPDATE board_cards SET team_id = coalesce(team_id, (SELECT t.id FROM teams t WHERE t.name = NEW.team)) WHERE id = NEW.id;
    INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
        SELECT team_id, 'card', 1, 1 FROM board_cards WHERE id = NEW.id AND team_id IS NOT NULL AND number IS NULL ON CONFLICT DO NOTHING;
    UPDATE team_counters SET next_number = next_number + 1
        WHERE kind = 'card' AND team_id = (SELECT team_id FROM board_cards WHERE id = NEW.id AND number IS NULL);
    UPDATE board_cards SET number = (SELECT c.next_number - 1 FROM team_counters c WHERE c.kind = 'card' AND c.team_id = board_cards.team_id)
        WHERE id = NEW.id AND team_id IS NOT NULL AND number IS NULL;
END;

CREATE TRIGGER tr_runs_number AFTER INSERT ON runs
BEGIN
    UPDATE runs SET team_id = (SELECT m.team_id FROM members m WHERE m.id = NEW.member_id) WHERE id = NEW.id;
    INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
        SELECT team_id, 'run', 1, 1 FROM runs WHERE id = NEW.id AND team_id IS NOT NULL AND number IS NULL ON CONFLICT DO NOTHING;
    UPDATE team_counters SET next_number = next_number + 1
        WHERE kind = 'run' AND team_id = (SELECT team_id FROM runs WHERE id = NEW.id AND number IS NULL);
    UPDATE runs SET number = (SELECT c.next_number - 1 FROM team_counters c WHERE c.kind = 'run' AND c.team_id = runs.team_id)
        WHERE id = NEW.id AND team_id IS NOT NULL AND number IS NULL;
END;

CREATE TRIGGER tr_host_task_runs_number AFTER INSERT ON host_task_runs
BEGIN
    INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
        SELECT team_id, 'host_task_run', 1, 1 FROM host_task_runs WHERE id = NEW.id AND number IS NULL ON CONFLICT DO NOTHING;
    UPDATE team_counters SET next_number = next_number + 1
        WHERE kind = 'host_task_run' AND team_id = (SELECT team_id FROM host_task_runs WHERE id = NEW.id AND number IS NULL);
    UPDATE host_task_runs SET number = (SELECT c.next_number - 1 FROM team_counters c WHERE c.kind = 'host_task_run' AND c.team_id = host_task_runs.team_id)
        WHERE id = NEW.id AND number IS NULL;
END;

CREATE TRIGGER tr_script_runs_number AFTER INSERT ON script_runs
BEGIN
    UPDATE script_runs SET team_id = (SELECT u.team_id FROM script_uses u WHERE u.id = NEW.use_id) WHERE id = NEW.id;
    INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
        SELECT team_id, 'script_run', 1, 1 FROM script_runs WHERE id = NEW.id AND team_id IS NOT NULL AND number IS NULL ON CONFLICT DO NOTHING;
    UPDATE team_counters SET next_number = next_number + 1
        WHERE kind = 'script_run' AND team_id = (SELECT team_id FROM script_runs WHERE id = NEW.id AND number IS NULL);
    UPDATE script_runs SET number = (SELECT c.next_number - 1 FROM team_counters c WHERE c.kind = 'script_run' AND c.team_id = script_runs.team_id)
        WHERE id = NEW.id AND team_id IS NOT NULL AND number IS NULL;
END;

-- A message: its team as above, its number from the team's counter; then, when the message has a team and its deliverable's
-- row has none, the deliverable becomes that team's and takes its number from the deliverable counter.
CREATE TRIGGER tr_messages_number AFTER INSERT ON messages
BEGIN
    UPDATE messages SET team_id = coalesce(
        (SELECT t.id FROM teams t WHERE instr(NEW.source, '/') > 1
            AND t.name = substr(NEW.source, 1, instr(NEW.source, '/') - 1)),
        (SELECT t.id FROM teams t WHERE NEW.type LIKE 'agent.instruction.%' AND instr(substr(NEW.type, 19), '/') > 1
            AND t.name = substr(substr(NEW.type, 19), 1, instr(substr(NEW.type, 19), '/') - 1)))
        WHERE seq = NEW.seq;
    INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
        SELECT team_id, 'message', 1, 1 FROM messages WHERE seq = NEW.seq AND team_id IS NOT NULL AND number IS NULL ON CONFLICT DO NOTHING;
    UPDATE team_counters SET next_number = next_number + 1
        WHERE kind = 'message' AND team_id = (SELECT team_id FROM messages WHERE seq = NEW.seq AND number IS NULL);
    UPDATE messages SET number = (SELECT c.next_number - 1 FROM team_counters c WHERE c.kind = 'message' AND c.team_id = messages.team_id)
        WHERE seq = NEW.seq AND team_id IS NOT NULL AND number IS NULL;
    UPDATE deliverable_heads SET team_id = (SELECT team_id FROM messages WHERE seq = NEW.seq)
        WHERE id = NEW.correlation_id AND NEW.correlation_id > 0 AND team_id IS NULL AND number IS NULL
            AND (SELECT team_id FROM messages WHERE seq = NEW.seq) IS NOT NULL;
    INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
        SELECT team_id, 'deliverable', 1, 1 FROM deliverable_heads WHERE id = NEW.correlation_id AND team_id IS NOT NULL AND number IS NULL ON CONFLICT DO NOTHING;
    UPDATE team_counters SET next_number = next_number + 1
        WHERE kind = 'deliverable' AND team_id = (SELECT team_id FROM deliverable_heads WHERE id = NEW.correlation_id AND number IS NULL);
    UPDATE deliverable_heads SET number = (SELECT c.next_number - 1 FROM team_counters c WHERE c.kind = 'deliverable' AND c.team_id = deliverable_heads.team_id)
        WHERE id = NEW.correlation_id AND team_id IS NOT NULL AND number IS NULL;
END;

-- A new deliverable's row (written after its first message): the team of its first message that has one.
CREATE TRIGGER tr_deliverable_heads_number AFTER INSERT ON deliverable_heads
BEGIN
    UPDATE deliverable_heads SET team_id =
        (SELECT m.team_id FROM messages m WHERE m.correlation_id = NEW.id AND m.team_id IS NOT NULL ORDER BY m.seq LIMIT 1)
        WHERE id = NEW.id AND team_id IS NULL;
    INSERT INTO team_counters (team_id, kind, next_number, legacy_below)
        SELECT team_id, 'deliverable', 1, 1 FROM deliverable_heads WHERE id = NEW.id AND team_id IS NOT NULL AND number IS NULL ON CONFLICT DO NOTHING;
    UPDATE team_counters SET next_number = next_number + 1
        WHERE kind = 'deliverable' AND team_id = (SELECT team_id FROM deliverable_heads WHERE id = NEW.id AND number IS NULL);
    UPDATE deliverable_heads SET number = (SELECT c.next_number - 1 FROM team_counters c WHERE c.kind = 'deliverable' AND c.team_id = deliverable_heads.team_id)
        WHERE id = NEW.id AND team_id IS NOT NULL AND number IS NULL;
END;
