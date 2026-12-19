-- Run once against an empty local database. Never drops existing data.
IF OBJECT_ID('Commands') IS NULL
CREATE TABLE Commands(
 Sequence bigint IDENTITY PRIMARY KEY,
 Id uniqueidentifier NOT NULL UNIQUE,
 ClientKey nvarchar(128) NOT NULL UNIQUE,
 Payload nvarchar(max) NOT NULL,
 AcceptedAt datetime2 NOT NULL DEFAULT SYSUTCDATETIME()
);
