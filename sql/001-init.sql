-- Idempotent local schema initialization. Never drops existing data.
IF OBJECT_ID('Commands') IS NULL
CREATE TABLE Commands(
 Sequence bigint IDENTITY PRIMARY KEY,
 Id uniqueidentifier NOT NULL UNIQUE,
 ClientKey nvarchar(128) NOT NULL UNIQUE,
 Payload nvarchar(max) NOT NULL,
 AcceptedAt datetime2 NOT NULL DEFAULT SYSUTCDATETIME()
);
IF COL_LENGTH('Commands','Published') IS NULL
    ALTER TABLE Commands ADD Published bit NOT NULL DEFAULT 0;
IF COL_LENGTH('Commands','Processed') IS NULL
    ALTER TABLE Commands ADD Processed bit NOT NULL DEFAULT 0;
IF OBJECT_ID('EngineState') IS NULL
    CREATE TABLE EngineState(Id int PRIMARY KEY CHECK(Id=1), Payload nvarchar(max) NOT NULL, Version bigint NOT NULL);
IF OBJECT_ID('MarketOutbox') IS NULL
    CREATE TABLE MarketOutbox(Version bigint PRIMARY KEY, Payload nvarchar(max) NOT NULL, Published bit NOT NULL DEFAULT 0);
IF OBJECT_ID('PipelineFailure') IS NULL
    CREATE TABLE PipelineFailure(Id int PRIMARY KEY CHECK(Id=1), Attempts int NOT NULL, Halted bit NOT NULL, LastFailureAt datetime2 NOT NULL);
IF OBJECT_ID('Executions') IS NULL
    CREATE TABLE Executions(
        CommandId uniqueidentifier NOT NULL,
        FillIndex int NOT NULL,
        Maker uniqueidentifier NOT NULL,
        Taker uniqueidentifier NOT NULL,
        Quantity int NOT NULL CHECK(Quantity>0),
        Price decimal(38,2) NOT NULL CHECK(Price>0),
        CONSTRAINT PK_Executions PRIMARY KEY(CommandId,FillIndex)
    );
