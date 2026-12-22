SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'dbo.UnifiJob', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.UnifiJob
    (
        Id bigint IDENTITY(1, 1) NOT NULL CONSTRAINT PK_UnifiJob PRIMARY KEY,
        ResourceKey nvarchar(400) NOT NULL,
        Method varchar(10) NOT NULL,
        Url nvarchar(2000) NOT NULL,
        Body nvarchar(max) NULL,
        Caller nvarchar(100) NOT NULL,
        Repeatable bit NOT NULL,
        Status varchar(10) NOT NULL CONSTRAINT CK_UnifiJob_Status CHECK (Status IN ('Pending', 'Running', 'Synced', 'Failed', 'Cancelled')),
        Attempts int NOT NULL CONSTRAINT DF_UnifiJob_Attempts DEFAULT (0),
        LastError nvarchar(2000) NULL,
        CreatedAt datetime2(3) NOT NULL CONSTRAINT DF_UnifiJob_CreatedAt DEFAULT (SYSUTCDATETIME()),
        NextAttemptAt datetime2(3) NULL,
        LockedUntil datetime2(3) NULL,
        FinishedAt datetime2(3) NULL
    );

    CREATE INDEX IX_UnifiJob_Resource ON dbo.UnifiJob (ResourceKey, Status, Id);
    CREATE INDEX IX_UnifiJob_Due ON dbo.UnifiJob (Status, NextAttemptAt, Id);
END;
GO

CREATE OR ALTER PROCEDURE dbo.UnifiJob_Enqueue
    @ResourceKey nvarchar(400),
    @Method varchar(10),
    @Url nvarchar(2000),
    @Body nvarchar(max),
    @Caller nvarchar(100),
    @Repeatable bit,
    @LastError nvarchar(2000),
    @NextAttemptAt datetime2(3)
AS
BEGIN
    SET NOCOUNT ON;

    INSERT INTO dbo.UnifiJob (ResourceKey, Method, Url, Body, Caller, Repeatable, Status, LastError, NextAttemptAt)
    VALUES (@ResourceKey, @Method, @Url, @Body, @Caller, @Repeatable, 'Pending', @LastError, @NextAttemptAt);

    SELECT CAST(SCOPE_IDENTITY() AS bigint) AS Id;
END;
GO

CREATE OR ALTER PROCEDURE dbo.UnifiJob_HasPending
    @ResourceKey nvarchar(400)
AS
BEGIN
    SET NOCOUNT ON;

    SELECT CAST(CASE WHEN EXISTS
    (
        SELECT 1
        FROM dbo.UnifiJob
        WHERE ResourceKey = @ResourceKey AND Status IN ('Pending', 'Running')
    ) THEN 1 ELSE 0 END AS bit) AS HasPending;
END;
GO

CREATE OR ALTER PROCEDURE dbo.UnifiJob_Claim
    @LeaseSeconds int
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Now datetime2(3) = SYSUTCDATETIME();
    DECLARE @Id bigint;

    BEGIN TRANSACTION;

    EXEC sys.sp_getapplock @Resource = N'UnifiJob_Claim', @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = -1;

    UPDATE dbo.UnifiJob
    SET Status = CASE WHEN Repeatable = 1 THEN 'Pending' ELSE 'Failed' END,
        LastError = CASE WHEN Repeatable = 1 THEN LastError ELSE N'The API stopped while sending this change. Check UniFi before trying again.' END,
        FinishedAt = CASE WHEN Repeatable = 1 THEN NULL ELSE @Now END,
        NextAttemptAt = @Now,
        LockedUntil = NULL
    WHERE Status = 'Running' AND LockedUntil < @Now;

    SELECT TOP (1) @Id = job.Id
    FROM dbo.UnifiJob AS job
    WHERE job.Status = 'Pending'
      AND job.NextAttemptAt <= @Now
      AND NOT EXISTS
      (
          SELECT 1
          FROM dbo.UnifiJob AS earlier
          WHERE earlier.ResourceKey = job.ResourceKey
            AND earlier.Status IN ('Pending', 'Running')
            AND earlier.Id < job.Id
      )
    ORDER BY job.NextAttemptAt, job.Id;

    UPDATE dbo.UnifiJob
    SET Status = 'Running',
        Attempts = Attempts + 1,
        LockedUntil = DATEADD(SECOND, @LeaseSeconds, @Now)
    WHERE Id = @Id;

    SELECT Id, Method, Url, Body, Caller, Attempts, Repeatable
    FROM dbo.UnifiJob
    WHERE Id = @Id;

    COMMIT TRANSACTION;
END;
GO

CREATE OR ALTER PROCEDURE dbo.UnifiJob_Finish
    @Id bigint,
    @Status varchar(10),
    @LastError nvarchar(2000),
    @NextAttemptAt datetime2(3)
AS
BEGIN
    SET NOCOUNT ON;

    UPDATE dbo.UnifiJob
    SET Status = @Status,
        LastError = @LastError,
        NextAttemptAt = @NextAttemptAt,
        LockedUntil = NULL,
        Body = CASE WHEN @Status = 'Synced' THEN NULL ELSE Body END,
        FinishedAt = CASE WHEN @Status = 'Pending' THEN NULL ELSE SYSUTCDATETIME() END
    WHERE Id = @Id AND Status = 'Running';
END;
GO

CREATE OR ALTER PROCEDURE dbo.UnifiJob_Get
    @Id bigint
AS
BEGIN
    SET NOCOUNT ON;

    SELECT Id, Status, Method, Url, Caller, Attempts, LastError, CreatedAt, NextAttemptAt, FinishedAt
    FROM dbo.UnifiJob
    WHERE Id = @Id;
END;
GO

CREATE OR ALTER PROCEDURE dbo.UnifiJob_List
    @Status varchar(10),
    @Take int
AS
BEGIN
    SET NOCOUNT ON;

    SELECT TOP (@Take) Id, Status, Method, Url, Caller, Attempts, LastError, CreatedAt, NextAttemptAt, FinishedAt
    FROM dbo.UnifiJob
    WHERE @Status IS NULL OR Status = @Status
    ORDER BY Id DESC;
END;
GO

CREATE OR ALTER PROCEDURE dbo.UnifiJob_Requeue
    @Id bigint
AS
BEGIN
    SET NOCOUNT ON;

    UPDATE dbo.UnifiJob
    SET Status = 'Pending',
        Attempts = 0,
        FinishedAt = NULL,
        NextAttemptAt = SYSUTCDATETIME()
    WHERE Id = @Id AND Status IN ('Pending', 'Failed');

    SELECT CAST(CASE WHEN @@ROWCOUNT = 1 THEN 1 ELSE 0 END AS bit) AS Changed;
END;
GO

CREATE OR ALTER PROCEDURE dbo.UnifiJob_Cancel
    @Id bigint
AS
BEGIN
    SET NOCOUNT ON;

    UPDATE dbo.UnifiJob
    SET Status = 'Cancelled',
        Body = NULL,
        NextAttemptAt = NULL,
        FinishedAt = SYSUTCDATETIME()
    WHERE Id = @Id AND Status IN ('Pending', 'Failed');

    SELECT CAST(CASE WHEN @@ROWCOUNT = 1 THEN 1 ELSE 0 END AS bit) AS Changed;
END;
GO

CREATE OR ALTER PROCEDURE dbo.UnifiJob_Purge
    @RetentionDays int
AS
BEGIN
    SET NOCOUNT ON;

    DELETE FROM dbo.UnifiJob
    WHERE Status IN ('Synced', 'Failed', 'Cancelled')
      AND FinishedAt < DATEADD(DAY, -@RetentionDays, SYSUTCDATETIME());
END;
GO
