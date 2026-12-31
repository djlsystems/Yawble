-- 0134 the end of a deliverable an import replayed over. 0132 put back a card whose newest move was to Done. A card the end of
-- its deliverable had put in Done (closed, completed, expired, or closed over a FAIL the person accepted) has no such move:
-- its trail says "deliverable closed" and the like. The end message is not in the export of a closed or expired deliverable
-- (what the person and the app write there has no team), so the replayed reports of the imported thread took the card out of
-- Done and nothing ended it again. This puts those cards back where the data proves it, the way 0132 does. Where 0132 ran
-- before, the replay may no longer show on the trail (its doubled lines are gone): the timeline still does.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.

-- A card is put back when it is not in Done, its newest end line (by time; the first of equal times) is one of the kinds
-- below, and: the replay shows, by a trail line written after the end line (by id) but dated before it (by time), or, for a
-- card whose timeline is read (not still to be rebuilt) and an end that is not an expiry, by a state line written after the
-- timeline's Done line of that moment but dated before it; no move by hand came after the end line (by id or time);
-- and nothing new came since: no assignment, told work or retry, and no report by a member. A card the completion left out
-- of Done on purpose has no end line, and a card nobody ended has none either, so neither is touched.
CREATE TEMP TABLE ended_0134 AS
SELECT c.id AS id, e.at AS at
  FROM board_cards c
  JOIN board_trail e ON e.id = (SELECT n.id FROM board_trail n WHERE n.card_id = c.id
                                   AND n.kind IN ('deliverable closed', 'deliverable done', 'deliverable expired', 'closed over a FAIL', 'won''t do')
                                 ORDER BY julianday(n.at) DESC, n.id ASC LIMIT 1)
 WHERE c.lane <> 'done'
   AND (EXISTS (SELECT 1 FROM board_trail r WHERE r.card_id = c.id AND r.id > e.id AND julianday(r.at) < julianday(e.at))
        OR (c.timeline_rebuild = 0 AND e.kind <> 'deliverable expired'
            AND EXISTS (SELECT 1 FROM board_timeline d
                          JOIN board_timeline s ON s.card_id = d.card_id AND s.kind = 'state' AND s.id > d.id AND julianday(s.at) < julianday(d.at)
                         WHERE d.card_id = c.id AND d.kind = 'state' AND d.done = 1
                           AND abs(julianday(d.at) - julianday(e.at)) < 2.0 / 86400)))
   AND NOT EXISTS (SELECT 1 FROM board_trail h WHERE h.card_id = c.id AND h.kind = 'moved'
                      AND (h.id > e.id OR julianday(h.at) >= julianday(e.at)))
   AND NOT EXISTS (SELECT 1 FROM board_trail w WHERE w.card_id = c.id AND julianday(w.at) > julianday(e.at)
                      AND (w.kind IN ('assigned', 'told', 'retry')
                           OR (w.kind IN ('progress', 'blocked', 'asked', 'failed', 'handed back', 'verdict')
                               AND w.source NOT IN ('board', 'you', 'schedule'))));

-- A Was done line on its timeline (0047) where the store writes one, never before its last state line.
INSERT INTO board_timeline (card_id, deliverable, member, kind, at, until, category, done, marker, rebuilt)
SELECT c.id, c.deliverable, c.member, 'state',
       max(u.at, coalesce((SELECT max(l.at) FROM board_timeline l WHERE l.card_id = c.id AND l.kind = 'state'), u.at)),
       NULL, 'was-done', 1, NULL, 0
  FROM ended_0134 u JOIN board_cards c ON c.id = u.id
 WHERE c.timeline_rebuild = 0
 ORDER BY c.id;

-- Placed, as the end left it: it stays in Done until new work arrives.
UPDATE board_cards
   SET status = 'done', lane = 'done', placed = 1,
       updated_at = max(updated_at, (SELECT u.at FROM ended_0134 u WHERE u.id = board_cards.id))
 WHERE id IN (SELECT id FROM ended_0134);

-- The trail line is written at the time of the repair, in the app's own time format (BoardStore.Now: round-trip "O").
INSERT INTO board_trail (card_id, at, source, kind, text)
SELECT id, strftime('%Y-%m-%dT%H:%M:%f', 'now') || '0000+00:00', 'board', 'done',
       'Moved to Done again: an import had replayed the card''s history over the end of its deliverable.'
  FROM ended_0134 ORDER BY id;

DROP TABLE ended_0134;
