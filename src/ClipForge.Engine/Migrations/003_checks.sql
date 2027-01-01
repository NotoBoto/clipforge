-- UPD-2: what stage 4 adds. The rules of 001 hold. $now is the time of the update.

ALTER TABLE clips ADD COLUMN state TEXT NOT NULL DEFAULT 'Making';                                         -- CLIP-1
ALTER TABLE clips ADD COLUMN decided_from TEXT;                                                            -- CLIP-2: where "undo" leads; NULL: no decision
ALTER TABLE clips ADD COLUMN sha256 TEXT;                                                                  -- CLIP-3, of the MP4; NULL: not counted yet, or there is no file
ALTER TABLE clips ADD COLUMN term_from TEXT;                                                               -- KEEP-2, KEEP-4; NULL: no decision
ALTER TABLE clips ADD COLUMN marks TEXT NOT NULL DEFAULT '[]' CHECK (json_valid(marks));                   -- INB-6
ALTER TABLE clips ADD COLUMN edit TEXT CHECK (json_valid(edit));                                           -- EDT-5; NULL: nothing waits to be rebuilt
-- clips.safety, 'not_checked' until now, holds the result of the check as JSON (UPD-1).

-- UPD-1: a clip that is ready was made without the checks. One still to be made goes the new way by itself.
UPDATE clips SET state = 'Unchecked'
WHERE EXISTS (SELECT 1 FROM steps WHERE steps.clip_id = clips.id AND name = 'Render' AND state = 'Done');

-- CHK-3: the last answer of every part of the check.
CREATE TABLE checks (
    clip_id  TEXT NOT NULL REFERENCES clips (id),
    part     TEXT NOT NULL,
    sha256   TEXT,                              -- of the MP4 it is about; NULL: there was no file
    version  TEXT NOT NULL,                     -- rules, request, model, dictionaries
    findings TEXT NOT NULL CHECK (json_valid(findings)),
    error    TEXT,                              -- CHK-6; set: this is not an answer yet; empty: the part has begun with the clip
    PRIMARY KEY (clip_id, part)
) STRICT;

ALTER TABLE settings ADD COLUMN swearing TEXT NOT NULL DEFAULT 'Allowed';                                  -- QSET-1
ALTER TABLE settings ADD COLUMN delete_videos INTEGER NOT NULL DEFAULT 1 CHECK (delete_videos IN (0, 1));  -- QSET-2
ALTER TABLE settings ADD COLUMN delete_declined INTEGER NOT NULL DEFAULT 1 CHECK (delete_declined IN (0, 1));             -- QSET-3
ALTER TABLE settings ADD COLUMN declined_days INTEGER NOT NULL DEFAULT 7 CHECK (declined_days BETWEEN 1 AND 365);         -- QSET-3
ALTER TABLE settings ADD COLUMN deletion_answer TEXT CHECK (deletion_answer IN ('yes', 'no'));             -- KEEP-5; NULL: not asked yet, nothing is deleted
ALTER TABLE settings ADD COLUMN updated_at TEXT;                                                           -- UPD-1: terms count only what happened later
ALTER TABLE settings ADD COLUMN clip_speed REAL NOT NULL DEFAULT 1 CHECK (clip_speed IN (1, 1.25, 1.5, 1.75, 2, 2.5, 3)); -- INB-5
UPDATE settings SET updated_at = $now;

-- STEP-11: steps of a clip the user declined hold nothing, unless it is being rebuilt. Nor do the checks: after a return to a copy they go on by themselves (DB-8).
DROP VIEW unfinished_recordings;
CREATE VIEW unfinished_recordings AS
SELECT id FROM recordings r
WHERE no_clips_reason IS NULL
  AND EXISTS (SELECT 1 FROM steps s WHERE s.recording_id = r.id AND s.state NOT IN ('Done', 'Cancelled')
    AND s.name NOT IN ('CheckFile', 'CheckTranscript', 'CheckFrames', 'CheckWords')
    AND NOT EXISTS (SELECT 1 FROM clips c WHERE c.id = s.clip_id AND c.state = 'Declined' AND c.edit IS NULL));
