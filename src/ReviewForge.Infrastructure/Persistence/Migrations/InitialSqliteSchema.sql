-- Frozen initial schema. Change later schemas through NEW migrations, never this file.
-- IF NOT EXISTS permits adoption only after the legacy-schema validator has succeeded.
CREATE TABLE IF NOT EXISTS "PushedFixes" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_PushedFixes" PRIMARY KEY AUTOINCREMENT,
    "RunId" TEXT NOT NULL,
    "Org" TEXT NOT NULL,
    "Project" TEXT NOT NULL,
    "RepositoryId" TEXT NOT NULL,
    "PrId" INTEGER NOT NULL,
    "DedupeKey" TEXT NOT NULL,
    "CommitSha" TEXT NOT NULL,
    "CommitSubject" TEXT NOT NULL,
    "ThreadId" INTEGER NULL,
    "Pushed" INTEGER NOT NULL,
    "AiDrafted" INTEGER NOT NULL,
    "ReplyPosted" INTEGER NOT NULL,
    "CreatedAt" TEXT NOT NULL
);
CREATE TABLE IF NOT EXISTS "ResolveActions" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_ResolveActions" PRIMARY KEY AUTOINCREMENT,
    "RunId" TEXT NOT NULL,
    "Org" TEXT NOT NULL,
    "Project" TEXT NOT NULL,
    "RepositoryId" TEXT NOT NULL,
    "PrId" INTEGER NOT NULL,
    "ThreadId" INTEGER NOT NULL,
    "Verdict" TEXT NOT NULL,
    "Outcome" TEXT NOT NULL,
    "CommitSha" TEXT NULL,
    "ReplyPosted" INTEGER NOT NULL,
    "CreatedAt" TEXT NOT NULL,
    "ReplyText" TEXT NULL
);
CREATE TABLE IF NOT EXISTS "Runs" (
    "Id" TEXT NOT NULL CONSTRAINT "PK_Runs" PRIMARY KEY,
    "Org" TEXT NOT NULL,
    "Project" TEXT NOT NULL,
    "RepositoryId" TEXT NOT NULL,
    "PrId" INTEGER NOT NULL,
    "HeadSha" TEXT NOT NULL,
    "Kind" TEXT NOT NULL,
    "Pipeline" TEXT NOT NULL,
    "StartedAt" TEXT NOT NULL,
    "StartedAtUtcTicks" INTEGER NOT NULL,
    "CompletedAt" TEXT NULL,
    "LastObservedCommentAt" TEXT NULL,
    "Success" INTEGER NOT NULL,
    "FindingObservationsJson" TEXT NULL,
    "DiagnosticsJson" TEXT NULL
);
CREATE TABLE IF NOT EXISTS "Findings" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_Findings" PRIMARY KEY AUTOINCREMENT,
    "RunId" TEXT NOT NULL,
    "DedupeKey" TEXT NOT NULL,
    "RuleId" TEXT NOT NULL,
    "Severity" TEXT NOT NULL,
    "Title" TEXT NOT NULL,
    "FilePath" TEXT NULL,
    "Line" INTEGER NULL,
    "ThreadId" INTEGER NULL,
    "AppliedFixJson" TEXT NULL,
    "FindingJson" TEXT NULL,
    "Published" INTEGER NOT NULL,
    "PublicationAttempted" INTEGER NOT NULL,
    CONSTRAINT "FK_Findings_Runs_RunId" FOREIGN KEY ("RunId") REFERENCES "Runs" ("Id") ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS "IX_Findings_DedupeKey" ON "Findings" ("DedupeKey");
CREATE INDEX IF NOT EXISTS "IX_Findings_RunId" ON "Findings" ("RunId");
CREATE INDEX IF NOT EXISTS "IX_PushedFixes_Org_Project_RepositoryId_PrId" ON "PushedFixes" ("Org", "Project", "RepositoryId", "PrId");
CREATE UNIQUE INDEX IF NOT EXISTS "IX_ResolveActions_Pr_Thread" ON "ResolveActions" ("Org", "Project", "RepositoryId", "PrId", "ThreadId");
CREATE INDEX IF NOT EXISTS "IX_Runs_HistoryTicks" ON "Runs" ("StartedAtUtcTicks" DESC, "Id" DESC);
CREATE INDEX IF NOT EXISTS "IX_Runs_Org_Project_RepositoryId_PrId" ON "Runs" ("Org", "Project", "RepositoryId", "PrId");
CREATE INDEX IF NOT EXISTS "IX_Runs_Org_Project_RepositoryId_PrId_CompletedAt" ON "Runs" ("Org", "Project", "RepositoryId", "PrId", "CompletedAt");
CREATE INDEX IF NOT EXISTS "IX_Runs_PrHistoryTicks" ON "Runs" ("Org", "Project", "RepositoryId", "PrId", "StartedAtUtcTicks" DESC, "Id" DESC);

-- Raw-SQL adapters share the database and migration history without EF entity mappings.
CREATE TABLE IF NOT EXISTS FindingDecisions (
    RunId TEXT NOT NULL, FindingId TEXT NOT NULL, HeadSha TEXT NOT NULL,
    State TEXT NOT NULL, Reason TEXT NULL, Actor TEXT NOT NULL,
    DecidedAt TEXT NOT NULL, Version INTEGER NOT NULL CHECK (Version > 0));
CREATE UNIQUE INDEX IF NOT EXISTS IX_FindingDecisions_RunId_FindingId_Version
    ON FindingDecisions (RunId, FindingId, Version);
CREATE TABLE IF NOT EXISTS ModelProfiles (
    RunId TEXT NOT NULL PRIMARY KEY, ProfileId TEXT NOT NULL,
    ObservedCalls INTEGER NOT NULL, Truncated INTEGER NOT NULL,
    Incomplete INTEGER NOT NULL, Finalized INTEGER NOT NULL,
    CompletedTicks INTEGER NULL, ExpiresTicks INTEGER NULL, Expired INTEGER NOT NULL DEFAULT 0,
    SchemaVersion INTEGER NOT NULL, SummaryJson TEXT NULL);
CREATE TABLE IF NOT EXISTS ModelCalls (
    RunId TEXT NOT NULL, Sequence INTEGER NOT NULL, CallId TEXT NOT NULL, MetadataJson TEXT NOT NULL,
    PRIMARY KEY (RunId, Sequence), UNIQUE (CallId));
CREATE TABLE IF NOT EXISTS ExecutionActivities (
    RunId TEXT NOT NULL, Sequence INTEGER NOT NULL, ActivityId TEXT NOT NULL, MetadataJson TEXT NOT NULL,
    PRIMARY KEY (RunId, Sequence), UNIQUE (ActivityId));
CREATE INDEX IF NOT EXISTS IX_ModelProfiles_Expiry ON ModelProfiles (Expired, ExpiresTicks);
CREATE TABLE IF NOT EXISTS RunExecutions (
    RunId TEXT NOT NULL PRIMARY KEY, CompletedTicks INTEGER NOT NULL);
CREATE TABLE IF NOT EXISTS QueuedRuns (
    RunId TEXT PRIMARY KEY,
    Org TEXT NOT NULL, Project TEXT NOT NULL, RepositoryId TEXT NOT NULL, PrId INTEGER NOT NULL,
    EnqueuedAt TEXT NOT NULL, HeadSha TEXT NULL,
    TraceParent TEXT NULL, TraceState TEXT NULL, Trigger TEXT NULL, Kind TEXT NULL,
    ForceReview INTEGER NOT NULL DEFAULT 0, ClaimedBy TEXT NULL, ClaimedAt TEXT NULL);
