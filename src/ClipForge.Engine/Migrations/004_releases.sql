-- docs/PUBLISH_SPEC.md: what going out to TikTok adds. The rules of 001 hold.

-- The TikTok accounts, each with its own limits. A row appears when an account is chosen or changed for the first time.
CREATE TABLE accounts (
    id          TEXT PRIMARY KEY NOT NULL CHECK (id <> ''),                         -- at Zernio; a new connection may give the same TikTok a new one
    user_id     TEXT,                                                               -- ACC-7: of TikTok; NULL: the service did not say
    user_name   TEXT,                                                               -- ACC-7: the login; NULL: the service was not asked yet
    publish     INTEGER NOT NULL DEFAULT 0 CHECK (publish IN (0, 1)),               -- PSET-1
    per_day     INTEGER NOT NULL DEFAULT 4 CHECK (per_day BETWEEN 1 AND 15),        -- PSET-2
    gap_min     INTEGER NOT NULL DEFAULT 120 CHECK (gap_min BETWEEN 1 AND 1440),    -- PSET-3
    from_hour   INTEGER NOT NULL DEFAULT 10 CHECK (from_hour BETWEEN 0 AND 23),     -- PSET-4
    to_hour     INTEGER NOT NULL DEFAULT 22 CHECK (to_hour BETWEEN 1 AND 24),
    text_before TEXT NOT NULL DEFAULT '',                                           -- TEXT-1
    text_after  TEXT NOT NULL DEFAULT '',
    stopped     TEXT,                                                               -- ONCE-6; set: nothing goes there until the user says so
    send_after  TEXT,                                                               -- rule 3: the service asked to wait (Retry-After)
    look_after  TEXT                                                                -- the same, answered to a question about a clip
) STRICT;

ALTER TABLE channels ADD COLUMN account TEXT REFERENCES accounts (id);                                         -- ACC-1; NULL: its clips go nowhere
ALTER TABLE settings ADD COLUMN publish_shelf_days INTEGER NOT NULL DEFAULT 7 CHECK (publish_shelf_days BETWEEN 1 AND 90);  -- PSET-6
ALTER TABLE settings ADD COLUMN publish_agreed_at TEXT;                                                        -- PSET-1, one consent for all
ALTER TABLE settings ADD COLUMN publish_stopped TEXT;                                                          -- ONCE-6; set: nothing goes anywhere
ALTER TABLE settings ADD COLUMN publish_send_after TEXT;                                                       -- as in accounts, for all of them
ALTER TABLE settings ADD COLUMN publish_look_after TEXT;

-- ONCE-1. No references: after a return to a copy a row comes from releases.jsonl and its clip may be unknown here.
CREATE TABLE releases (
    id           TEXT PRIMARY KEY NOT NULL,     -- GUID, also the idempotency key
    clip_id      TEXT NOT NULL,
    recording_id TEXT NOT NULL,
    channel_id   TEXT NOT NULL,
    start_s      REAL NOT NULL,
    end_s        REAL NOT NULL,
    sha256       TEXT,                          -- of the MP4 the user accepted; NULL: the row came from the file
    text         TEXT,                          -- TEXT-3, as the user saw it; NULL: the same
    account      TEXT NOT NULL,
    state        TEXT NOT NULL,
    step         INTEGER NOT NULL,              -- grows with every change since the sending; 0: it is not in releases.jsonl
    asked_at     TEXT NOT NULL,
    sent_at      TEXT,
    changed_at   TEXT NOT NULL,
    post_id      TEXT,
    url          TEXT,
    reason       TEXT
) STRICT;

-- Rule 4: a clip has one release that is not known to have failed, whatever the account.
CREATE UNIQUE INDEX releases_once ON releases (clip_id) WHERE state <> 'NotOut';
