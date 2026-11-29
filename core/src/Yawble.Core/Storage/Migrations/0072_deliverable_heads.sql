-- 0072 one row per deliverable, and one per team a deliverable touched, so that the deliverables lists and the expiry
-- sweep read these rows and not every message.
--
-- deliverable_heads: a deliverable (its id is its first message's seq, messages.correlation_id) with its first and
-- last message time, its message count, its newest seq, the seq of its newest end (deliverable.completed, .closed or
-- .expired), the seq of its newest instruction (type agent.instruction.<member>) and the seq of its first message
-- from a member (a source with a '/'). It has ended when last_end is newer than last_instr.
--
-- deliverable_teams: the teams a deliverable touched: the team of each message's source (<team>/<member>) and of each
-- instruction's addressee (agent.instruction.<team>/<member>), in lower case.
--
-- The bus writes both in the transaction that appends a message (Bus/BusStore.cs, Append). This step fills them from
-- the messages a database already holds.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.

CREATE TABLE deliverable_heads (
    id           INTEGER PRIMARY KEY NOT NULL,
    first_at     TEXT NOT NULL,
    last_at      TEXT NOT NULL,
    n            INTEGER NOT NULL,
    max_seq      INTEGER NOT NULL,
    last_end     INTEGER,
    last_instr   INTEGER,
    first_member INTEGER
) STRICT;

CREATE INDEX ix_deliverable_heads_max_seq ON deliverable_heads(max_seq);

CREATE TABLE deliverable_teams (
    team        TEXT NOT NULL,
    deliverable INTEGER NOT NULL,
    PRIMARY KEY (team, deliverable)
) STRICT, WITHOUT ROWID;

INSERT INTO deliverable_heads (id, first_at, last_at, n, max_seq, last_end, last_instr, first_member)
SELECT correlation_id, min(occurred_at), max(occurred_at), count(*), max(seq),
       max(CASE WHEN type IN ('deliverable.completed', 'deliverable.closed', 'deliverable.expired') THEN seq END),
       max(CASE WHEN type LIKE 'agent.instruction.%' THEN seq END),
       min(CASE WHEN instr(source, '/') > 0 THEN seq END)
FROM messages GROUP BY correlation_id;

INSERT OR IGNORE INTO deliverable_teams (team, deliverable)
SELECT lower(substr(source, 1, instr(source, '/') - 1)), correlation_id FROM messages WHERE instr(source, '/') > 1;

INSERT OR IGNORE INTO deliverable_teams (team, deliverable)
SELECT lower(substr(substr(type, 19), 1, instr(substr(type, 19), '/') - 1)), correlation_id FROM messages
WHERE type LIKE 'agent.instruction.%' AND instr(substr(type, 19), '/') > 1;
