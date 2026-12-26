-- 0125 the mark on a Connection that a team move made: the id of that move, until the person takes the Connection over.
-- connections.made_by_move: NULL for every Connection the person made or took over. A move that brings secrets by name writes none into a
-- Connection that has the mark (another move made it, and the person has not looked at it yet), and lists those secrets to be set again.
-- Set by the move's own INSERT; kept by every save except the person's own save and a completed sign-in, which clear it in the save's
-- transaction. It lives in the row itself, so it outlives the move_created rows (dropped after 14 days or when the notes are dismissed).
-- It is never sent to the page and never put in a package.
-- Filled here for the Connections that move_created already names, where both the row id and the uid match (a row deleted and made again
-- under the same id or name is another row and gets no mark).
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
ALTER TABLE connections ADD COLUMN made_by_move TEXT NULL;
UPDATE connections SET made_by_move = (
    SELECT m.move_id FROM move_created m
    WHERE m.type = 'connection' AND m.row_id = connections.id AND m.row_uid = connections.uid
    ORDER BY m.id LIMIT 1)
WHERE EXISTS (
    SELECT 1 FROM move_created m
    WHERE m.type = 'connection' AND m.row_id = connections.id AND m.row_uid = connections.uid);
