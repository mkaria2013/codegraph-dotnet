SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF COL_LENGTH(N'dbo.Nodes', N'MemberKind') IS NULL
BEGIN
    ALTER TABLE dbo.Nodes ADD MemberKind NVARCHAR(40) NULL
        CONSTRAINT DF_Nodes_MemberKind DEFAULT 'Method';
END;
GO

IF COL_LENGTH(N'dbo.Nodes', N'RoutePath') IS NULL
BEGIN
    ALTER TABLE dbo.Nodes ADD RoutePath NVARCHAR(300) NULL;
END;
GO

UPDATE dbo.Nodes
SET MemberKind = 'Method'
WHERE MemberKind IS NULL;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'idx_nodes_routepath')
    CREATE INDEX idx_nodes_routepath ON dbo.Nodes(RoutePath);
GO

IF COL_LENGTH(N'dbo.Nodes', N'ProductId') IS NULL
BEGIN
    ALTER TABLE dbo.Nodes ADD ProductId NVARCHAR(40) NULL;
END;
GO

IF COL_LENGTH(N'dbo.Nodes', N'SourceId') IS NULL
BEGIN
    ALTER TABLE dbo.Nodes ADD SourceId NVARCHAR(40) NULL;
END;
GO

IF COL_LENGTH(N'dbo.Nodes', N'Role') IS NULL
BEGIN
    ALTER TABLE dbo.Nodes ADD Role NVARCHAR(40) NULL;
END;
GO

UPDATE dbo.Nodes
SET ProductId = N'default'
WHERE ProductId IS NULL;
GO

UPDATE dbo.Nodes
SET SourceId = N'main'
WHERE SourceId IS NULL;
GO

IF EXISTS
(
    SELECT 1
    FROM sys.columns
    WHERE object_id = OBJECT_ID(N'dbo.Nodes')
      AND name = N'ProductId'
      AND is_nullable = 1
)
BEGIN
    ALTER TABLE dbo.Nodes ALTER COLUMN ProductId NVARCHAR(40) NOT NULL;
END;
GO

IF EXISTS
(
    SELECT 1
    FROM sys.columns
    WHERE object_id = OBJECT_ID(N'dbo.Nodes')
      AND name = N'SourceId'
      AND is_nullable = 1
)
BEGIN
    ALTER TABLE dbo.Nodes ALTER COLUMN SourceId NVARCHAR(40) NOT NULL;
END;
GO

IF COL_LENGTH(N'dbo.Edges', N'ProductId') IS NULL
BEGIN
    ALTER TABLE dbo.Edges ADD ProductId NVARCHAR(40) NULL;
END;
GO

IF COL_LENGTH(N'dbo.Edges', N'SourceId') IS NULL
BEGIN
    ALTER TABLE dbo.Edges ADD SourceId NVARCHAR(40) NULL;
END;
GO

UPDATE dbo.Edges
SET ProductId = N'default'
WHERE ProductId IS NULL;
GO

UPDATE dbo.Edges
SET SourceId = N'main'
WHERE SourceId IS NULL;
GO

IF EXISTS
(
    SELECT 1
    FROM sys.columns
    WHERE object_id = OBJECT_ID(N'dbo.Edges')
      AND name = N'ProductId'
      AND is_nullable = 1
)
BEGIN
    ALTER TABLE dbo.Edges ALTER COLUMN ProductId NVARCHAR(40) NOT NULL;
END;
GO

IF EXISTS
(
    SELECT 1
    FROM sys.columns
    WHERE object_id = OBJECT_ID(N'dbo.Edges')
      AND name = N'SourceId'
      AND is_nullable = 1
)
BEGIN
    ALTER TABLE dbo.Edges ALTER COLUMN SourceId NVARCHAR(40) NOT NULL;
END;
GO

IF EXISTS
(
    SELECT 1
    FROM sys.columns
    WHERE object_id = OBJECT_ID(N'dbo.Nodes')
      AND name = N'Layer'
      AND max_length < 256
)
BEGIN
    ALTER TABLE dbo.Nodes ALTER COLUMN Layer NVARCHAR(128) NOT NULL;
END;
GO

IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'idx_nodes_layer' AND object_id = OBJECT_ID(N'dbo.Nodes'))
BEGIN
    DROP INDEX idx_nodes_layer ON dbo.Nodes;
END;
GO

IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'idx_nodes_routepath' AND object_id = OBJECT_ID(N'dbo.Nodes'))
BEGIN
    DROP INDEX idx_nodes_routepath ON dbo.Nodes;
END;
GO

IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'idx_edges_caller' AND object_id = OBJECT_ID(N'dbo.Edges'))
BEGIN
    DROP INDEX idx_edges_caller ON dbo.Edges;
END;
GO

IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'idx_edges_callee' AND object_id = OBJECT_ID(N'dbo.Edges'))
BEGIN
    DROP INDEX idx_edges_callee ON dbo.Edges;
END;
GO

IF EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_Edges_Caller' AND parent_object_id = OBJECT_ID(N'dbo.Edges'))
BEGIN
    ALTER TABLE dbo.Edges DROP CONSTRAINT FK_Edges_Caller;
END;
GO

IF EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_Edges_Callee' AND parent_object_id = OBJECT_ID(N'dbo.Edges'))
BEGIN
    ALTER TABLE dbo.Edges DROP CONSTRAINT FK_Edges_Callee;
END;
GO

IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UQ_Edges_EdgeKey' AND object_id = OBJECT_ID(N'dbo.Edges'))
   AND EXISTS
   (
       SELECT 1
       FROM sys.computed_columns
       WHERE object_id = OBJECT_ID(N'dbo.Edges')
         AND name = N'EdgeKey'
         AND definition NOT LIKE N'%SourceId%'
   )
BEGIN
    ALTER TABLE dbo.Edges DROP CONSTRAINT UQ_Edges_EdgeKey;
END;
GO

IF EXISTS
(
    SELECT 1
    FROM sys.computed_columns
    WHERE object_id = OBJECT_ID(N'dbo.Edges')
      AND name = N'EdgeKey'
      AND definition NOT LIKE N'%SourceId%'
)
BEGIN
    ALTER TABLE dbo.Edges DROP COLUMN EdgeKey;
END;
GO

IF NOT EXISTS
(
    SELECT 1
    FROM sys.key_constraints kc
    INNER JOIN sys.index_columns ic
        ON ic.object_id = kc.parent_object_id
       AND ic.index_id = kc.unique_index_id
    INNER JOIN sys.columns c
        ON c.object_id = ic.object_id
       AND c.column_id = ic.column_id
    WHERE kc.parent_object_id = OBJECT_ID(N'dbo.Nodes')
      AND kc.[type] = 'PK'
      AND c.name = N'SourceId'
)
BEGIN
    DECLARE @PrimaryKey sysname;
    SELECT @PrimaryKey = kc.name
    FROM sys.key_constraints kc
    WHERE kc.parent_object_id = OBJECT_ID(N'dbo.Nodes')
      AND kc.[type] = 'PK';

    IF @PrimaryKey IS NOT NULL
    BEGIN
        DECLARE @DropPrimaryKey nvarchar(400) = N'ALTER TABLE dbo.Nodes DROP CONSTRAINT ' + QUOTENAME(@PrimaryKey) + N';';
        EXEC sys.sp_executesql @DropPrimaryKey;
    END;

    ALTER TABLE dbo.Nodes
        ADD CONSTRAINT PK_Nodes PRIMARY KEY CLUSTERED (SourceId, MethodId);
END;
GO

IF COL_LENGTH(N'dbo.Edges', N'EdgeKey') IS NULL
BEGIN
    ALTER TABLE dbo.Edges ADD EdgeKey AS CONVERT
    (
        BINARY(32),
        HASHBYTES
        (
            'SHA2_256',
            CONVERT(VARBINARY(MAX), SourceId)
                + 0x7C + CONVERT(VARBINARY(MAX), CallerId)
                + 0x7C + CONVERT(VARBINARY(MAX), CalleeId)
                + 0x7C + CONVERT(VARBINARY(MAX), EdgeType)
        )
    ) PERSISTED;
END;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UQ_Edges_EdgeKey' AND object_id = OBJECT_ID(N'dbo.Edges'))
BEGIN
    ALTER TABLE dbo.Edges ADD CONSTRAINT UQ_Edges_EdgeKey UNIQUE NONCLUSTERED (EdgeKey);
END;
GO

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_Edges_Caller' AND parent_object_id = OBJECT_ID(N'dbo.Edges'))
BEGIN
    ALTER TABLE dbo.Edges
        ADD CONSTRAINT FK_Edges_Caller
        FOREIGN KEY (SourceId, CallerId) REFERENCES dbo.Nodes (SourceId, MethodId);
END;
GO

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_Edges_Callee' AND parent_object_id = OBJECT_ID(N'dbo.Edges'))
BEGIN
    ALTER TABLE dbo.Edges
        ADD CONSTRAINT FK_Edges_Callee
        FOREIGN KEY (SourceId, CalleeId) REFERENCES dbo.Nodes (SourceId, MethodId);
END;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'idx_nodes_layer' AND object_id = OBJECT_ID(N'dbo.Nodes'))
BEGIN
    CREATE INDEX idx_nodes_layer ON dbo.Nodes(SourceId, Layer);
END;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'idx_nodes_routepath' AND object_id = OBJECT_ID(N'dbo.Nodes'))
BEGIN
    CREATE INDEX idx_nodes_routepath ON dbo.Nodes(SourceId, RoutePath);
END;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'idx_edges_caller' AND object_id = OBJECT_ID(N'dbo.Edges'))
BEGIN
    CREATE INDEX idx_edges_caller ON dbo.Edges(SourceId, CallerId);
END;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'idx_edges_callee' AND object_id = OBJECT_ID(N'dbo.Edges'))
BEGIN
    CREATE INDEX idx_edges_callee ON dbo.Edges(SourceId, CalleeId);
END;
GO

IF COL_LENGTH(N'dbo.Nodes', N'Payload') IS NULL
BEGIN
    ALTER TABLE dbo.Nodes ADD Payload VARBINARY(MAX) NULL;
END;
GO

IF COL_LENGTH(N'dbo.Nodes', N'LayerKey') IS NULL
BEGIN
    ALTER TABLE dbo.Nodes ADD LayerKey BINARY(32) NULL;
END;
GO

IF COL_LENGTH(N'dbo.Edges', N'EdgeTypeKey') IS NULL
BEGIN
    ALTER TABLE dbo.Edges ADD EdgeTypeKey BINARY(32) NULL;
END;
GO

IF EXISTS
(
    SELECT 1
    FROM sys.computed_columns
    WHERE object_id = OBJECT_ID(N'dbo.Edges')
      AND name = N'EdgeKey'
      AND ISNULL(definition, N'') NOT LIKE N'%EdgeTypeKey%'
)
BEGIN
    IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UQ_Edges_EdgeKey' AND object_id = OBJECT_ID(N'dbo.Edges'))
    BEGIN
        ALTER TABLE dbo.Edges DROP CONSTRAINT UQ_Edges_EdgeKey;
    END;

    ALTER TABLE dbo.Edges DROP COLUMN EdgeKey;

    ALTER TABLE dbo.Edges ADD EdgeKey AS CONVERT
    (
        BINARY(32),
        HASHBYTES
        (
            'SHA2_256',
            CONVERT(VARBINARY(MAX), SourceId)
                + 0x7C + CONVERT(VARBINARY(MAX), CallerId)
                + 0x7C + CONVERT(VARBINARY(MAX), CalleeId)
                + 0x7C + CONVERT(VARBINARY(MAX), ISNULL(EdgeType, N''))
                + 0x7C + ISNULL(CONVERT(VARBINARY(MAX), EdgeTypeKey), 0x)
        )
    ) PERSISTED;
END;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UQ_Edges_EdgeKey' AND object_id = OBJECT_ID(N'dbo.Edges'))
   AND COL_LENGTH(N'dbo.Edges', N'EdgeKey') IS NOT NULL
BEGIN
    ALTER TABLE dbo.Edges ADD CONSTRAINT UQ_Edges_EdgeKey UNIQUE NONCLUSTERED (EdgeKey);
END;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'idx_nodes_layerkey' AND object_id = OBJECT_ID(N'dbo.Nodes'))
   AND COL_LENGTH(N'dbo.Nodes', N'LayerKey') IS NOT NULL
BEGIN
    CREATE INDEX idx_nodes_layerkey ON dbo.Nodes(SourceId, LayerKey);
END;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'idx_edges_edgetypekey' AND object_id = OBJECT_ID(N'dbo.Edges'))
   AND COL_LENGTH(N'dbo.Edges', N'EdgeTypeKey') IS NOT NULL
BEGIN
    CREATE INDEX idx_edges_edgetypekey ON dbo.Edges(SourceId, EdgeTypeKey);
END;
GO
