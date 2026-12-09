-- 0094 a one-time clean-up of the board: finished cards held in To Do or In Progress because someone had placed them
-- there. A placed card kept its lane when its run finished, so work that was done stayed on the board as still to do.
-- A card moves to Done when all of these hold:
--   it was placed (placed = 1);
--   it is in the To Do or In Progress lane (lane 'todo' or 'in-progress'); Done and Needs You are never touched;
--   its status says the work finished: 'completed', 'handback' or 'done' (a queued, running, stopped, blocked, failed
--   or needs-decision card is left alone);
--   its deliverable has ended (its newest completed, closed or expired message is newer than its newest instruction,
--   as BusStore.DeliverableEnded reads it), or it has no deliverable, or the deliverable is gone (as 0093 treats them).
-- Each moved card: lane 'done' with its status kept (each of the three already reads as Done); placed = 0, so the
-- board places it from its status again; updated_at the later of its own and its deliverable's end; one trail line
-- saying why; and a Was done line on its timeline (0047) where the store writes one, at the same time (never before its
-- last state line). A card whose timeline is still to be rebuilt from its trail (timeline_rebuild = 1) gets it from
-- the trail line ('done' ends it in Done there).
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.

CREATE TEMP TABLE finished_0094 AS
SELECT c.id AS id,
       max(c.updated_at, coalesce((SELECT m.occurred_at FROM deliverable_heads h JOIN messages m ON m.seq = h.last_end
                                    WHERE h.id = c.deliverable), c.updated_at)) AS at
  FROM board_cards c
 WHERE c.placed = 1
   AND c.lane IN ('todo', 'in-progress')
   AND c.status IN ('completed', 'handback', 'done')
   AND (c.deliverable IS NULL
        OR NOT EXISTS (SELECT 1 FROM deliverable_heads h WHERE h.id = c.deliverable)
        OR EXISTS (SELECT 1 FROM deliverable_heads h WHERE h.id = c.deliverable
                      AND h.last_end IS NOT NULL AND (h.last_instr IS NULL OR h.last_instr < h.last_end)));

INSERT INTO board_timeline (card_id, deliverable, member, kind, at, until, category, done, marker, rebuilt)
SELECT c.id, c.deliverable, c.member, 'state',
       max(s.at, coalesce((SELECT max(l.at) FROM board_timeline l WHERE l.card_id = c.id AND l.kind = 'state'), s.at)),
       NULL, 'was-done', 1, NULL, 0
  FROM finished_0094 s JOIN board_cards c ON c.id = s.id
 WHERE c.timeline_rebuild = 0
 ORDER BY c.id;

-- The trail line is written at the time of the clean-up, in the app's own time format (BoardStore.Now: round-trip "O").
INSERT INTO board_trail (card_id, at, source, kind, text)
SELECT id, strftime('%Y-%m-%dT%H:%M:%f', 'now') || '0000+00:00', 'board', 'done',
       'Moved to Done by the board clean-up because its work had finished and its deliverable had ended.'
  FROM finished_0094 ORDER BY id;

UPDATE board_cards
   SET lane = 'done', placed = 0, updated_at = (SELECT s.at FROM finished_0094 s WHERE s.id = board_cards.id)
 WHERE id IN (SELECT id FROM finished_0094);

DROP TABLE finished_0094;
