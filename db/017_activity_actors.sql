/* =========================================================
   VantraFlow — 017_activity_actors.sql
   The activity log says who or what did each thing, and from
   where:

     flow.Activity  new columns:
       ActorType  user (someone in the studio), apikey (the
                  developer API, ActorName the key's name),
                  automation (a flow run, by the engine) or
                  system (Flow itself, such as auto-pause).
       RunId      the run a line is about (a failed run, a
                  run started, retried or cancelled).
       Ip         where a person or key acted from.
       UserAgent  their browser or client, cut to 200.
     IX_Activity_At  for the date filter and the yearly prune.

   Until it has run, the log keeps working as before (people's
   changes only). The probe (TeamRepository.ActorsProbeSql)
   looks for IX_Activity_At, made last, by name in sys.indexes.

   Azure-ready: no USE, no GO. Run it as one batch connected to
   `vantraflow`, after db/011. Changes go through EXEC() so the
   batch compiles before they exist. Idempotent: safe to re-run.
   ========================================================= */

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET ARITHABORT ON;
SET NUMERIC_ROUNDABORT OFF;

-- Needs db/011 (flow.Activity): stop before changing anything if it hasn't run.
IF OBJECT_ID(N'flow.Activity', N'U') IS NULL
    THROW 51017, N'Run db/011_team.sql on this database first, then run this again. Nothing was changed.', 1;

IF COL_LENGTH(N'flow.Activity', N'ActorType') IS NULL
    EXEC(N'ALTER TABLE flow.Activity ADD ActorType NVARCHAR(16) NOT NULL CONSTRAINT DF_Activity_ActorType DEFAULT N''user'';');

IF OBJECT_ID(N'flow.CK_Activity_ActorType', N'C') IS NULL
    EXEC(N'ALTER TABLE flow.Activity ADD CONSTRAINT CK_Activity_ActorType CHECK (ActorType IN (N''user'', N''apikey'', N''automation'', N''system''));');

IF COL_LENGTH(N'flow.Activity', N'RunId') IS NULL
    EXEC(N'ALTER TABLE flow.Activity ADD RunId NVARCHAR(40) NULL;');

IF COL_LENGTH(N'flow.Activity', N'Ip') IS NULL
    EXEC(N'ALTER TABLE flow.Activity ADD Ip NVARCHAR(64) NULL;');

IF COL_LENGTH(N'flow.Activity', N'UserAgent') IS NULL
    EXEC(N'ALTER TABLE flow.Activity ADD UserAgent NVARCHAR(200) NULL;');

-- The probe's index, made last.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Activity_At' AND object_id = OBJECT_ID(N'flow.Activity'))
    EXEC(N'CREATE INDEX IX_Activity_At ON flow.Activity (At);');
