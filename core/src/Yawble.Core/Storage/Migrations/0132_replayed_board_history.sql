-- 0132 the board history an import replayed. An import left the board to read the imported thread again wherever its
-- cursor was not at the head (a new computer had none), and the replay was applied over the imported cards: a move by the
-- person or the Manager is a trail line, not a message, so it was undone, and what the thread had written was written a
-- second time. The import passes over those messages now; this puts right the teams imported before.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.

-- A card was undone when its newest move (by time) is to Done, lines written after that move (by id) are older than it, it
-- is not in Done, and nothing new came since: no assignment, told work or retry, and no report by a member. It is moved
-- to Done again. This comes before the doubled lines go: they are what shows the replay.
CREATE TEMP TABLE undone_0132 AS
SELECT c.id AS id, m.at AS at
  FROM board_cards c
  JOIN board_trail m ON m.id = (SELECT n.id FROM board_trail n WHERE n.card_id = c.id AND n.kind = 'moved'
                                 ORDER BY julianday(n.at) DESC, n.id DESC LIMIT 1)
 WHERE c.lane <> 'done'
   AND m.text LIKE 'Moved to Done%'
   AND EXISTS (SELECT 1 FROM board_trail r WHERE r.card_id = c.id AND r.id > m.id AND julianday(r.at) < julianday(m.at))
   AND NOT EXISTS (SELECT 1 FROM board_trail w WHERE w.card_id = c.id AND julianday(w.at) > julianday(m.at)
                      AND (w.kind IN ('assigned', 'told', 'retry')
                           OR (w.kind IN ('progress', 'blocked', 'asked', 'failed', 'handed back', 'verdict')
                               AND w.source NOT IN ('board', 'you', 'schedule'))));

-- A Was done line on its timeline (0047) where the store writes one, never before its last state line.
INSERT INTO board_timeline (card_id, deliverable, member, kind, at, until, category, done, marker, rebuilt)
SELECT c.id, c.deliverable, c.member, 'state',
       max(u.at, coalesce((SELECT max(l.at) FROM board_timeline l WHERE l.card_id = c.id AND l.kind = 'state'), u.at)),
       NULL, 'was-done', 1, NULL, 0
  FROM undone_0132 u JOIN board_cards c ON c.id = u.id
 WHERE c.timeline_rebuild = 0
 ORDER BY c.id;

-- Placed, as the move left it: it stays in Done until new work arrives.
UPDATE board_cards
   SET status = 'done', lane = 'done', placed = 1,
       updated_at = max(updated_at, (SELECT u.at FROM undone_0132 u WHERE u.id = board_cards.id))
 WHERE id IN (SELECT id FROM undone_0132);

-- A trail line written twice: the same card, time, source, kind and text. The first is kept. One hand-back can write the
-- same verdict line, and the board the same comment, twice over: those go only when something newer was written between
-- the two, which only a replay does.
DELETE FROM board_trail
 WHERE kind NOT IN ('verdict', 'comment')
   AND id NOT IN (SELECT min(id) FROM board_trail GROUP BY card_id, at, source, kind, text);

DELETE FROM board_trail
 WHERE id IN (SELECT d.id
                FROM board_trail d
                JOIN board_trail o ON o.card_id = d.card_id AND o.id < d.id AND o.at = d.at AND o.source = d.source
                                  AND o.kind = d.kind AND o.text = d.text
               WHERE d.kind IN ('verdict', 'comment')
                 AND EXISTS (SELECT 1 FROM board_trail x WHERE x.card_id = d.card_id AND x.id > o.id AND x.id < d.id
                                AND julianday(x.at) > julianday(d.at)));

-- The trail line is written at the time of the repair, in the app's own time format (BoardStore.Now: round-trip "O").
INSERT INTO board_trail (card_id, at, source, kind, text)
SELECT id, strftime('%Y-%m-%dT%H:%M:%f', 'now') || '0000+00:00', 'board', 'done',
       'Moved to Done again: an import had replayed the card''s history over this move.'
  FROM undone_0132 ORDER BY id;

-- The timeline's markers, stalls, lease waits and scheduled waits written twice (a message makes each once). Lines of a
-- deliverable with no card too.
DELETE FROM board_timeline
 WHERE (kind <> 'state' OR until IS NOT NULL)
   AND id NOT IN (SELECT min(id) FROM board_timeline WHERE kind <> 'state' OR until IS NOT NULL
                   GROUP BY card_id, deliverable, member, kind, at, until, category, done, marker);

DROP TABLE undone_0132;
