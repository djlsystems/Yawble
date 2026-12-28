-- 0131 message numbers an import left as they were on the old computer. An imported team's messages get new numbers, but
-- deliverable_heads' max_seq, last_end, last_instr and first_member, and messages.origin_seq, kept the old ones: they named
-- another message or none, and one ended deliverable whose end was not found failed the whole Deliverables list. The
-- import moves them now; this puts right the rows of teams imported before. Rows that agree with their messages are not
-- touched.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.

-- The deliverable's own messages say all four (as 0072 filled them).
UPDATE deliverable_heads AS h SET (max_seq, last_end, last_instr, first_member) = (
    SELECT max(m.seq),
           max(CASE WHEN m.type IN ('deliverable.completed', 'deliverable.closed', 'deliverable.expired') THEN m.seq END),
           max(CASE WHEN m.type LIKE 'agent.instruction.%' THEN m.seq END),
           min(CASE WHEN instr(m.source, '/') > 0 THEN m.seq END)
    FROM messages m WHERE m.correlation_id = h.id)
WHERE h.max_seq <> (SELECT max(m.seq) FROM messages m WHERE m.correlation_id = h.id);

-- A message's origin is in its own deliverable: the message that started it.
UPDATE messages SET origin_seq = correlation_id
WHERE origin_seq <> correlation_id
  AND NOT EXISTS (SELECT 1 FROM messages o WHERE o.seq = messages.origin_seq AND o.correlation_id = messages.correlation_id);

-- A script's open decision that is no message of its team: while it stood, three more failures asked nothing. Cleared, the
-- next ones ask again.
UPDATE script_uses SET failure_decision_seq = NULL
WHERE failure_decision_seq IS NOT NULL
  AND NOT EXISTS (SELECT 1 FROM messages m WHERE m.seq = script_uses.failure_decision_seq AND (m.team_id IS NULL OR m.team_id = script_uses.team_id));
