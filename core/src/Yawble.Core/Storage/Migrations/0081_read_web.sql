-- 0081 the team setting "Read the web": whether a team's runs may read (GET/HEAD only) https sites that are not on
-- their allowlist, through the gateway's own TLS interception with this computer's Read the web CA. Off by default.
-- read_web_passthrough: a JSON array of host names the person made plain tunnels (a client that pins its certificates
-- and refuses the CA); for those hosts CONNECT stays a blind tunnel. The CA itself is in the credential store, never here.
-- gateway_events.bytes: the response bytes a read-the-web request passed back (null for every other row), which the
-- grouped per-host query sums.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
ALTER TABLE teams ADD COLUMN read_web INTEGER NOT NULL DEFAULT 0;
ALTER TABLE teams ADD COLUMN read_web_passthrough TEXT NOT NULL DEFAULT '[]';
ALTER TABLE gateway_events ADD COLUMN bytes INTEGER;
