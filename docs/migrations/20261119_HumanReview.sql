BEGIN TRANSACTION;
CREATE TABLE [DetectionReviews] (
    [Id] bigint NOT NULL IDENTITY,
    [DetectionId] bigint NOT NULL,
    [ReviewerUserId] uniqueidentifier NOT NULL,
    [VersionNo] int NOT NULL,
    [Verdict] nvarchar(20) NOT NULL,
    [Comment] nvarchar(500) NULL,
    [CreatedAtUtc] datetime2 NOT NULL,
    CONSTRAINT [PK_DetectionReviews] PRIMARY KEY ([Id]),
    CONSTRAINT [CK_DetectionReviews_VersionNo] CHECK ([VersionNo] >= 1),
    CONSTRAINT [FK_DetectionReviews_AspNetUsers_ReviewerUserId] FOREIGN KEY ([ReviewerUserId]) REFERENCES [AspNetUsers] ([Id]) ON DELETE NO ACTION,
    CONSTRAINT [FK_DetectionReviews_Detections_DetectionId] FOREIGN KEY ([DetectionId]) REFERENCES [Detections] ([Id]) ON DELETE NO ACTION
);

CREATE TABLE [ReviewDisputes] (
    [Id] uniqueidentifier NOT NULL,
    [DetectionId] bigint NOT NULL,
    [OrganizationUnitId] uniqueidentifier NOT NULL,
    [MissionId] uniqueidentifier NOT NULL,
    [FlightId] uniqueidentifier NOT NULL,
    [State] nvarchar(20) NOT NULL,
    [EffectiveVerdict] nvarchar(20) NULL,
    [OpenedAtUtc] datetime2 NOT NULL,
    [UpdatedAtUtc] datetime2 NOT NULL,
    [RowVersion] rowversion NOT NULL,
    CONSTRAINT [PK_ReviewDisputes] PRIMARY KEY ([Id]),
    CONSTRAINT [FK_ReviewDisputes_Detections_DetectionId] FOREIGN KEY ([DetectionId]) REFERENCES [Detections] ([Id]) ON DELETE NO ACTION,
    CONSTRAINT [FK_ReviewDisputes_Flights_FlightId] FOREIGN KEY ([FlightId]) REFERENCES [Flights] ([Id]) ON DELETE NO ACTION,
    CONSTRAINT [FK_ReviewDisputes_Missions_MissionId] FOREIGN KEY ([MissionId]) REFERENCES [Missions] ([Id]) ON DELETE NO ACTION,
    CONSTRAINT [FK_ReviewDisputes_OrganizationUnits_OrganizationUnitId] FOREIGN KEY ([OrganizationUnitId]) REFERENCES [OrganizationUnits] ([Id]) ON DELETE NO ACTION
);

CREATE TABLE [ReviewDisputeEvents] (
    [Id] bigint NOT NULL IDENTITY,
    [DisputeId] uniqueidentifier NOT NULL,
    [Action] nvarchar(20) NOT NULL,
    [EffectiveVerdict] nvarchar(20) NULL,
    [Reason] nvarchar(500) NULL,
    [ActorUserId] uniqueidentifier NOT NULL,
    [OccurredAtUtc] datetime2 NOT NULL,
    CONSTRAINT [PK_ReviewDisputeEvents] PRIMARY KEY ([Id]),
    CONSTRAINT [FK_ReviewDisputeEvents_AspNetUsers_ActorUserId] FOREIGN KEY ([ActorUserId]) REFERENCES [AspNetUsers] ([Id]) ON DELETE NO ACTION,
    CONSTRAINT [FK_ReviewDisputeEvents_ReviewDisputes_DisputeId] FOREIGN KEY ([DisputeId]) REFERENCES [ReviewDisputes] ([Id]) ON DELETE NO ACTION
);

CREATE UNIQUE INDEX [IX_DetectionReviews_DetectionId_ReviewerUserId_VersionNo] ON [DetectionReviews] ([DetectionId], [ReviewerUserId], [VersionNo]);

CREATE INDEX [IX_DetectionReviews_ReviewerUserId] ON [DetectionReviews] ([ReviewerUserId]);

CREATE INDEX [IX_ReviewDisputeEvents_ActorUserId] ON [ReviewDisputeEvents] ([ActorUserId]);

CREATE INDEX [IX_ReviewDisputeEvents_DisputeId] ON [ReviewDisputeEvents] ([DisputeId]);

CREATE UNIQUE INDEX [IX_ReviewDisputes_DetectionId] ON [ReviewDisputes] ([DetectionId]);

CREATE INDEX [IX_ReviewDisputes_FlightId] ON [ReviewDisputes] ([FlightId]);

CREATE INDEX [IX_ReviewDisputes_MissionId] ON [ReviewDisputes] ([MissionId]);

CREATE INDEX [IX_ReviewDisputes_OrganizationUnitId_State] ON [ReviewDisputes] ([OrganizationUnitId], [State]);


CREATE TRIGGER dbo.TR_DetectionReviews_AppendOnly ON dbo.DetectionReviews INSTEAD OF UPDATE, DELETE AS
BEGIN
    THROW 51020, 'Review versions are append-only.', 1;
END


CREATE TRIGGER dbo.TR_ReviewDisputeEvents_AppendOnly ON dbo.ReviewDisputeEvents INSTEAD OF UPDATE, DELETE AS
BEGIN
    THROW 51021, 'Dispute history is append-only.', 1;
END


CREATE TRIGGER dbo.TR_ReviewDisputes_NoDelete ON dbo.ReviewDisputes INSTEAD OF DELETE AS
BEGIN
    THROW 51022, 'Review disputes cannot be deleted.', 1;
END


CREATE TRIGGER dbo.TR_ReviewDisputes_Guard ON dbo.ReviewDisputes AFTER UPDATE AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (SELECT 1 FROM inserted i JOIN deleted d ON i.Id = d.Id
               WHERE i.DetectionId <> d.DetectionId OR i.OrganizationUnitId <> d.OrganizationUnitId
                  OR i.MissionId <> d.MissionId OR i.FlightId <> d.FlightId OR i.OpenedAtUtc <> d.OpenedAtUtc)
        THROW 51023, 'Dispute target and custody are immutable.', 1;
END

INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
VALUES (N'20261119170414_HumanReview', N'10.0.14');

COMMIT;
GO

