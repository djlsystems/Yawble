-- 0070 the code concierge's model: the model the person picked for the agent of a script's chat.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
--
-- scripts.code_model: the model of scripts.code_agent for this script's chat, passed to the agent's CLI as a team
-- member's own model is; NULL: the agent's default model. It is cleared when another agent is picked.
ALTER TABLE scripts ADD COLUMN code_model TEXT NULL;
