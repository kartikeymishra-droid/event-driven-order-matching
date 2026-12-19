-- Run once against an empty local database. Never drops existing data.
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
