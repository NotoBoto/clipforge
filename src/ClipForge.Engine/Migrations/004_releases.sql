-- docs/PUBLISH_SPEC.md: what going out to TikTok adds. The rules of 001 hold.

ALTER TABLE settings ADD COLUMN publish INTEGER NOT NULL DEFAULT 0 CHECK (publish IN (0, 1));                   -- PSET-1
ALTER TABLE settings ADD COLUMN publish_account TEXT;                                                          -- the id at Zernio, not a name; NULL: not chosen
ALTER TABLE settings ADD COLUMN publish_per_day INTEGER NOT NULL DEFAULT 4 CHECK (publish_per_day BETWEEN 1 AND 15);          -- PSET-2
ALTER TABLE settings ADD COLUMN publish_gap_min INTEGER NOT NULL DEFAULT 120 CHECK (publish_gap_min BETWEEN 1 AND 1440);      -- PSET-3
ALTER TABLE settings ADD COLUMN publish_from INTEGER NOT NULL DEFAULT 10 CHECK (publish_from BETWEEN 0 AND 23);               -- PSET-4, hours
ALTER TABLE settings ADD COLUMN publish_to INTEGER NOT NULL DEFAULT 22 CHECK (publish_to BETWEEN 1 AND 24);
ALTER TABLE settings ADD COLUMN publish_shelf_days INTEGER NOT NULL DEFAULT 7 CHECK (publish_shelf_days BETWEEN 1 AND 90);  -- PSET-6
ALTER TABLE settings ADD COLUMN text_before TEXT NOT NULL DEFAULT '';                                          -- TEXT-1
ALTER TABLE settings ADD COLUMN text_after TEXT NOT NULL DEFAULT '';
ALTER TABLE settings ADD COLUMN publish_stopped TEXT;                                                          -- ONCE-6; set: nothing is sent until the user says so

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

-- Rule 4: a clip has one release that is not known to have failed.
CREATE UNIQUE INDEX releases_once ON releases (clip_id) WHERE state <> 'NotOut';
