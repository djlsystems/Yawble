-- 0079 a mailbox's send: who a team may send to through it, how, and how much; and the sends counted against the caps.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
--
-- email_send_policies: one per mailbox (email_integrations) and team. recipients is a JSON list of exact addresses and
-- "@domain" rules in lower case; no row, or an empty list, means the team cannot send through the mailbox. mode 'send' sends at
-- once; 'ask' waits for the person's approval in Needs you (integration_asks). daily_cap counts the team's sends through the
-- mailbox in the last 24 hours, run_cap one script run's; max_attachment_bytes is all of one send's files together.
-- Deleted with its mailbox or its team (ON DELETE CASCADE).
CREATE TABLE email_send_policies (
    email_id             INTEGER NOT NULL REFERENCES email_integrations(id) ON DELETE CASCADE,
    team_id              INTEGER NOT NULL REFERENCES teams(id) ON DELETE CASCADE,
    mode                 TEXT    NOT NULL DEFAULT 'send' CHECK (mode IN ('send', 'ask')),
    recipients           TEXT    NOT NULL DEFAULT '[]',
    daily_cap            INTEGER NOT NULL DEFAULT 50,
    run_cap              INTEGER NOT NULL DEFAULT 10,
    max_attachment_bytes INTEGER NOT NULL DEFAULT 10485760,
    updated_at           TEXT    NOT NULL,
    PRIMARY KEY (email_id, team_id)
) STRICT;

-- email_sends: one row per send that went out (or is going out: the row is taken before SMTP and given back when the send fails),
-- only for the caps; no address, subject or content. Rows older than 2 days are deleted by the next send
-- (IntegrationService.ReserveSend), and with their mailbox or team.
CREATE TABLE email_sends (
    id       INTEGER PRIMARY KEY AUTOINCREMENT,
    email_id INTEGER NOT NULL REFERENCES email_integrations(id) ON DELETE CASCADE,
    team_id  INTEGER NOT NULL REFERENCES teams(id) ON DELETE CASCADE,
    run_id   INTEGER NULL,
    at       TEXT    NOT NULL
) STRICT;

CREATE INDEX ix_email_sends_team_at ON email_sends(email_id, team_id, at);
