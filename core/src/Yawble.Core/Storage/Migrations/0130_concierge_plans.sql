-- 0130 a plan the person agreed to in a Concierge chat: finished calls (a tool and every argument) that wait for a
-- deliverable of a team to end. A chat has at most one active plan. Teams are kept by id, so a renamed team stays the
-- same team; the name is what it was called when the plan was recorded.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
CREATE TABLE concierge_plans (
    id              INTEGER PRIMARY KEY AUTOINCREMENT,
    conversation_id TEXT NOT NULL REFERENCES concierge_conversations(id) ON DELETE CASCADE,
    message_id      INTEGER NOT NULL,        -- the person's message whose turn recorded the plan
    agreed_at       TEXT NOT NULL,           -- when they wrote it
    team            TEXT NOT NULL,           -- the team of the deliverable the plan waits for
    team_id         INTEGER NOT NULL,
    deliverable     INTEGER NOT NULL,
    step_count      INTEGER NOT NULL CHECK (step_count BETWEEN 1 AND 10),
    since_seq       INTEGER NOT NULL,        -- bus messages after this one are still to be matched
    turns           INTEGER NOT NULL DEFAULT 0, -- plan turns in a row since the person last wrote
    due             INTEGER NOT NULL DEFAULT 0 CHECK (due IN (0, 1)), -- 1: what the plan waited for ended well, its next step may be done
    offer           INTEGER NOT NULL DEFAULT 0 CHECK (offer IN (0, 1, 2)), -- the due step: 0 no turn was given for it yet, 1 its turn runs, 2 that turn ended without doing it
    held            TEXT NULL CHECK (held IS NULL OR held = 'cloud'),
    created_at      TEXT NOT NULL,
    expires_at      TEXT NOT NULL,
    state           TEXT NOT NULL CHECK (state IN ('active', 'done', 'stopped', 'replaced', 'expired', 'turns', 'failed', 'interrupted')),
    ended_at        TEXT NULL
);
CREATE UNIQUE INDEX concierge_plans_one_active ON concierge_plans(conversation_id) WHERE state = 'active';
CREATE INDEX concierge_plans_by_conversation ON concierge_plans(conversation_id, id);

CREATE TABLE concierge_plan_steps (
    plan_id     INTEGER NOT NULL REFERENCES concierge_plans(id) ON DELETE CASCADE,
    n           INTEGER NOT NULL CHECK (n BETWEEN 1 AND 10),
    tool        TEXT NOT NULL,
    team        TEXT NOT NULL,
    team_id     INTEGER NOT NULL,
    args        TEXT NOT NULL,               -- JSON object in one canonical form, without the team
    text        TEXT NOT NULL,               -- one line for the person, made by the app
    detail      TEXT NOT NULL,               -- the whole call for the person, made by the app
    needs       TEXT NULL CHECK (needs IS NULL OR needs IN ('click', 'yes')),
    state       TEXT NOT NULL DEFAULT 'pending' CHECK (state IN ('pending', 'running', 'asked', 'waiting', 'done')),
    deliverable INTEGER NULL,                -- the deliverable the step started
    run_id      INTEGER NULL,                -- the program run the step started
    request     TEXT NULL,                   -- the request the step waits on
    asked_after INTEGER NULL,                -- the person's newest message when it asked: only a later one can be their yes
    started_at  TEXT NULL,
    ended_at    TEXT NULL,
    PRIMARY KEY (plan_id, n)
);
