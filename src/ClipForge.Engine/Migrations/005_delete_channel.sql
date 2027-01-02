-- DEL-6: deleting a whole channel. The rules of 001 hold.

-- The journal outlives what it tells about, so its numbers are no references any more. Its rows are copied as they are:
-- nothing in it is changed or deleted (rule 8), and neither are the triggers of 001.
CREATE TABLE journal_new (
    id           INTEGER PRIMARY KEY AUTOINCREMENT,
    at           TEXT NOT NULL,
    actor        TEXT NOT NULL CHECK (actor IN ('Program', 'User')),
    event        TEXT NOT NULL,
    channel_id   TEXT,
    recording_id TEXT,
    candidate_id INTEGER,
    clip_id      TEXT,
    reason       TEXT NOT NULL CHECK (reason <> ''),
    scores       TEXT CHECK (json_valid(scores)),
    settings     TEXT CHECK (json_valid(settings)),
    details      TEXT CHECK (json_valid(details))
) STRICT;

INSERT INTO journal_new (id, at, actor, event, channel_id, recording_id, candidate_id, clip_id, reason, scores, settings, details)
SELECT id, at, actor, event, channel_id, recording_id, candidate_id, clip_id, reason, scores, settings, details FROM journal ORDER BY id;

DROP TABLE journal;
ALTER TABLE journal_new RENAME TO journal;

CREATE TRIGGER journal_no_update BEFORE UPDATE ON journal
BEGIN SELECT RAISE(ABORT, 'journal rows are never changed'); END;

CREATE TRIGGER journal_no_delete BEFORE DELETE ON journal
BEGIN SELECT RAISE(ABORT, 'journal rows are never deleted'); END;

-- INSERT OR REPLACE deletes the old row without firing the DELETE trigger.
CREATE TRIGGER journal_no_replace BEFORE INSERT ON journal
WHEN EXISTS (SELECT 1 FROM journal WHERE id = NEW.id)
BEGIN SELECT RAISE(ABORT, 'journal rows are never replaced'); END;

-- The files of deleted recordings that may still be on the disk. Numbers only: a path is made from them (DEL-3).
CREATE TABLE deletions (
    recording_id TEXT NOT NULL CHECK (recording_id <> '' AND recording_id NOT GLOB '*[^0-9]*'),
    clip_id      TEXT                           -- NULL: the files of the recording itself
) STRICT;

CREATE UNIQUE INDEX deletions_once ON deletions (recording_id, ifnull(clip_id, ''));
