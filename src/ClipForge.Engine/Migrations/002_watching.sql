-- WIN-7: what stage 3 adds. The rules of 001 hold: UTC times, names of the C# enums, a released file is never edited.

ALTER TABLE channels ADD COLUMN watched INTEGER NOT NULL DEFAULT 1 CHECK (watched IN (0, 1));
ALTER TABLE channels ADD COLUMN twitch_id TEXT CHECK (twitch_id <> '' AND twitch_id NOT GLOB '*[^0-9]*');  -- WATCH-7; NULL: not known yet
ALTER TABLE channels ADD COLUMN gone INTEGER NOT NULL DEFAULT 0 CHECK (gone IN (0, 1));                    -- WATCH-7
ALTER TABLE channels ADD COLUMN search_from TEXT;                                                          -- WATCH-3; NULL: no bound yet
ALTER TABLE channels ADD COLUMN after_restore INTEGER NOT NULL DEFAULT 0 CHECK (after_restore IN (0, 1));  -- WIN-8
ALTER TABLE channels ADD COLUMN scenes TEXT CHECK (json_valid(scenes));                                    -- CH-6: only for the window
ALTER TABLE channels ADD COLUMN draft TEXT CHECK (json_valid(draft));                                      -- CAM-12

CREATE UNIQUE INDEX channels_twitch_id ON channels (twitch_id);

-- WATCH-3, decided by the user: a channel from before this update waits for "Watch".
UPDATE channels SET watched = 0;

ALTER TABLE recordings ADD COLUMN title TEXT;                                                              -- NULL: Twitch was not asked
ALTER TABLE recordings ADD COLUMN max_length_s INTEGER CHECK (max_length_s BETWEEN 10 AND 180);            -- CH-5: copied with profile_selection
UPDATE recordings SET max_length_s = 180 WHERE profile_selection IS NOT NULL;

ALTER TABLE clips ADD COLUMN max_length_s INTEGER NOT NULL DEFAULT 180;                                    -- DB-5

-- WATCH-2. The number of the recording may be known before the recording is in the queue, so it is no reference.
CREATE TABLE streams (
    id            INTEGER PRIMARY KEY,
    channel_id    TEXT NOT NULL REFERENCES channels (id),
    stream_id     TEXT NOT NULL CHECK (stream_id <> '' AND stream_id NOT GLOB '*[^0-9]*'),        -- Twitch number
    title         TEXT,
    started_at    TEXT NOT NULL,
    ended_at      TEXT,
    last_length_s REAL,                                  -- of the former check
    state         TEXT NOT NULL,
    rejected      INTEGER NOT NULL DEFAULT 0,            -- downloaded files not taken (SRC-3)
    recording_id  TEXT CHECK (recording_id <> '' AND recording_id NOT GLOB '*[^0-9]*'),
    search_since  TEXT,                                  -- the hour of looking for the recording
    wait_since    TEXT,                                  -- the day of waiting until it is ready
    was_not_ready INTEGER NOT NULL DEFAULT 0 CHECK (was_not_ready IN (0, 1)),
    after_restore INTEGER NOT NULL DEFAULT 0 CHECK (after_restore IN (0, 1)),                     -- WIN-8
    cancelled     INTEGER NOT NULL DEFAULT 0 CHECK (cancelled IN (0, 1))  -- by the user, before the number of the recording was known
) STRICT;

CREATE UNIQUE INDEX streams_recording ON streams (recording_id);
CREATE UNIQUE INDEX streams_without_recording ON streams (stream_id) WHERE recording_id IS NULL;

-- NOTE-1: the matters the user has been told about.
CREATE TABLE notices (
    matter TEXT PRIMARY KEY NOT NULL
) STRICT;

CREATE TABLE settings (
    id                  INTEGER PRIMARY KEY CHECK (id = 1),
    paused              INTEGER NOT NULL DEFAULT 0 CHECK (paused IN (0, 1)),                      -- WIN-2
    max_length_s        INTEGER NOT NULL DEFAULT 180 CHECK (max_length_s BETWEEN 10 AND 180),     -- SET-5
    recordings_limit_gb INTEGER CHECK (recordings_limit_gb > 0),                                  -- DISK-1; NULL: the default of the code
    sound               INTEGER NOT NULL DEFAULT 1 CHECK (sound IN (0, 1)),                       -- SET-4
    without_chat        INTEGER NOT NULL DEFAULT 0                                                -- NOTE-9: recordings in a row
) STRICT;

INSERT INTO settings (id) VALUES (1);
