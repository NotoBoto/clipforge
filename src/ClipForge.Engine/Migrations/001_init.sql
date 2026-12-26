-- DB-3. A released file is never edited: a change is the next number.
-- Times are UTC, ISO 8601. File paths are relative to the data folder. States, steps and events are
-- the names of the C# enums.

CREATE TABLE channels (
    id      TEXT PRIMARY KEY NOT NULL,          -- GUID
    name    TEXT NOT NULL UNIQUE,               -- Twitch login
    profile TEXT NOT NULL CHECK (json_valid(profile))
) STRICT;

CREATE TABLE recordings (
    id                 TEXT PRIMARY KEY NOT NULL CHECK (id <> '' AND id NOT GLOB '*[^0-9]*'),  -- Twitch number
    channel_id         TEXT NOT NULL REFERENCES channels (id),
    added_at           TEXT NOT NULL,
    stream_started_at  TEXT,
    length_s           REAL,
    downloaded_at      TEXT,
    download_age_s     REAL,                    -- SRC-7; NULL: unknown
    silent_chunks      INTEGER,                 -- SRC-7; NULL: unknown
    chat               TEXT CHECK (chat IN ('yes', 'empty', 'none')),  -- NULL: not decided yet
    video_path         TEXT,
    chat_path          TEXT,
    alerts_path        TEXT,
    video_deleted_at   TEXT,
    profile_speech     TEXT CHECK (json_valid(profile_speech)),     -- CH-5: the profile when speech began
    profile_selection  TEXT CHECK (json_valid(profile_selection)),  -- CH-5: the profile when selection began
    no_clips_reason    TEXT                     -- set: finished without clips (SEL-14, ASR-4)
) STRICT;

CREATE TABLE candidates (
    id              INTEGER PRIMARY KEY,
    recording_id    TEXT NOT NULL REFERENCES recordings (id),
    place           INTEGER,                    -- place in the list; NULL: dropped before ranking
    start_s         REAL NOT NULL,
    end_s           REAL NOT NULL CHECK (end_s > start_s),
    first_score     REAL NOT NULL,
    first_reason    TEXT NOT NULL,
    score           REAL NOT NULL,
    reason          TEXT NOT NULL,
    merged_from     TEXT NOT NULL CHECK (json_valid(merged_from)),
    not_clip_reason TEXT                        -- NULL: became a clip
) STRICT;

CREATE TABLE clips (
    id               TEXT PRIMARY KEY NOT NULL, -- GUID
    recording_id     TEXT NOT NULL REFERENCES recordings (id),
    candidate_id     INTEGER NOT NULL UNIQUE REFERENCES candidates (id),
    start_s          REAL NOT NULL,
    end_s            REAL NOT NULL CHECK (end_s > start_s),
    first_score      REAL NOT NULL,
    first_reason     TEXT NOT NULL,
    score            REAL NOT NULL,
    reason           TEXT NOT NULL,
    chat_bursts      TEXT NOT NULL CHECK (json_valid(chat_bursts)),
    donations        TEXT NOT NULL CHECK (json_valid(donations)),
    model            TEXT NOT NULL,
    requests_version TEXT NOT NULL,
    min_length_s     INTEGER NOT NULL,
    design           TEXT NOT NULL CHECK (json_valid(design)),
    caption          TEXT NOT NULL,             -- empty is an ordinary case (CAP-4)
    video_path       TEXT NOT NULL,
    sheet_path       TEXT NOT NULL,
    file_deleted_at  TEXT,
    safety           TEXT NOT NULL DEFAULT 'not_checked'
) STRICT;

CREATE TABLE steps (
    id           INTEGER PRIMARY KEY,
    recording_id TEXT NOT NULL REFERENCES recordings (id),
    clip_id      TEXT REFERENCES clips (id),    -- NULL: a step of the whole recording
    name         TEXT NOT NULL,
    state        TEXT NOT NULL,
    attempts     INTEGER NOT NULL DEFAULT 0,
    gpu_stops    INTEGER NOT NULL DEFAULT 0,
    space_stops  INTEGER NOT NULL DEFAULT 0,
    round        INTEGER NOT NULL DEFAULT 0,
    reason       TEXT,
    begun        INTEGER NOT NULL DEFAULT 0,    -- FILE-2: a file under the ready name is this step's own
    started_at   TEXT,
    finished_at  TEXT
) STRICT;

CREATE UNIQUE INDEX steps_once ON steps (recording_id, ifnull(clip_id, ''), name);

CREATE TABLE transcripts (
    id           INTEGER PRIMARY KEY,
    recording_id TEXT NOT NULL REFERENCES recordings (id),
    clip_id      TEXT REFERENCES clips (id),
    kind         TEXT NOT NULL CHECK (kind IN ('first', 'second')),
    model        TEXT NOT NULL,
    settings     TEXT NOT NULL CHECK (json_valid(settings)),
    path         TEXT NOT NULL
) STRICT;

CREATE UNIQUE INDEX transcripts_once ON transcripts (recording_id, ifnull(clip_id, ''), kind);

CREATE VIEW unfinished_recordings AS
SELECT id FROM recordings r
WHERE no_clips_reason IS NULL
  AND EXISTS (SELECT 1 FROM steps s WHERE s.recording_id = r.id AND s.state NOT IN ('Done', 'Cancelled'));

-- DB-6. The journal of decisions: rows are only added.
CREATE TABLE journal (
    id           INTEGER PRIMARY KEY AUTOINCREMENT,
    at           TEXT NOT NULL,
    actor        TEXT NOT NULL CHECK (actor IN ('Program', 'User')),
    event        TEXT NOT NULL,
    channel_id   TEXT REFERENCES channels (id),
    recording_id TEXT REFERENCES recordings (id),
    candidate_id INTEGER REFERENCES candidates (id),
    clip_id      TEXT REFERENCES clips (id),
    reason       TEXT NOT NULL CHECK (reason <> ''),
    scores       TEXT CHECK (json_valid(scores)),
    settings     TEXT CHECK (json_valid(settings)),
    details      TEXT CHECK (json_valid(details))
) STRICT;

CREATE TRIGGER journal_no_update BEFORE UPDATE ON journal
BEGIN SELECT RAISE(ABORT, 'journal rows are never changed'); END;

CREATE TRIGGER journal_no_delete BEFORE DELETE ON journal
BEGIN SELECT RAISE(ABORT, 'journal rows are never deleted'); END;

-- INSERT OR REPLACE deletes the old row without firing the DELETE trigger.
CREATE TRIGGER journal_no_replace BEFORE INSERT ON journal
WHEN EXISTS (SELECT 1 FROM journal WHERE id = NEW.id)
BEGIN SELECT RAISE(ABORT, 'journal rows are never replaced'); END;
