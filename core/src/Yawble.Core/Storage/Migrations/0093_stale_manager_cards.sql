-- 0093 a one-time clean-up of the board: Manager cards left in Needs You after their deliverable ended. Later Manager
-- runs of other deliverables used to write onto them, so they came back to Needs You with nothing left to do there.
-- A card moves to Done when all of these hold:
--   its member is the team's Manager (the name 'Manager' or the team's member with role manager, any letter case);
--   it is in the Needs You lane (lane 'blocked'), whatever its status;
--   nobody placed it there (placed = 0): a card a person or the Manager moved keeps the lane it was given;
--   its deliverable has ended (its newest completed, closed or expired message is newer than its newest instruction,
--   as BusStore.DeliverableEnded reads it), or it has no deliverable, or the deliverable is gone.
-- Each moved card: status and lane 'done'; updated_at the later of its own and its deliverable's end, so the card
-- keeps its place among the old work; one trail line saying why; and a Was done line on its timeline (0047) where the
-- store writes one, at the same time (never before its last state line). A card whose timeline is still to be rebuilt
-- from its trail (timeline_rebuild = 1) gets it from the trail line ('done' ends it in Done there).
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.

CREATE TEMP TABLE stale_0093 AS
SELECT c.id AS id,
       max(c.updated_at, coalesce((SELECT m.occurred_at FROM deliverable_heads h JOIN messages m ON m.seq = h.last_end
                                    WHERE h.id = c.deliverable), c.updated_at)) AS at
  FROM board_cards c
 WHERE c.lane = 'blocked'
   AND c.placed = 0
   AND c.member IS NOT NULL
   AND (c.member = 'Manager' COLLATE NOCASE
        OR EXISTS (SELECT 1 FROM members mb JOIN teams t ON t.id = mb.team_id
                    WHERE mb.role = 'manager' AND t.name = c.team COLLATE NOCASE AND mb.name = c.member COLLATE NOCASE))
   AND (c.deliverable IS NULL
        OR NOT EXISTS (SELECT 1 FROM deliverable_heads h WHERE h.id = c.deliverable)
        OR EXISTS (SELECT 1 FROM deliverable_heads h WHERE h.id = c.deliverable
                      AND h.last_end IS NOT NULL AND (h.last_instr IS NULL OR h.last_instr < h.last_end)));

INSERT INTO board_timeline (card_id, deliverable, member, kind, at, until, category, done, marker, rebuilt)
SELECT c.id, c.deliverable, c.member, 'state',
       max(s.at, coalesce((SELECT max(l.at) FROM board_timeline l WHERE l.card_id = c.id AND l.kind = 'state'), s.at)),
       NULL, 'was-done', 1, NULL, 0
  FROM stale_0093 s JOIN board_cards c ON c.id = s.id
 WHERE c.timeline_rebuild = 0
 ORDER BY c.id;

-- The trail line is written at the time of the clean-up, in the app's own time format (BoardStore.Now: round-trip "O").
INSERT INTO board_trail (card_id, at, source, kind, text)
SELECT id, strftime('%Y-%m-%dT%H:%M:%f', 'now') || '0000+00:00', 'board', 'done',
       'Moved to Done by the board clean-up because its deliverable had ended.'
  FROM stale_0093 ORDER BY id;

UPDATE board_cards
   SET status = 'done', lane = 'done', updated_at = (SELECT s.at FROM stale_0093 s WHERE s.id = board_cards.id)
 WHERE id IN (SELECT id FROM stale_0093);

DROP TABLE stale_0093;
