IF OBJECT_ID(N'dbo.Nodes', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Nodes
    (
        MethodId NVARCHAR(450) NOT NULL PRIMARY KEY,
        Name NVARCHAR(256) NOT NULL,
        ClassName NVARCHAR(256) NOT NULL,
        Namespace NVARCHAR(256) NOT NULL,
        Layer NVARCHAR(50) NOT NULL,
        FilePath NVARCHAR(500) NOT NULL,
        LineStart INT NULL,
        LineEnd INT NULL,
        Summary NVARCHAR(1000) NULL,
        BodyHash CHAR(64) NOT NULL,
        LastSeen DATETIME2 NOT NULL,
        Active BIT NOT NULL CONSTRAINT DF_Nodes_Active DEFAULT 1,
        MemberKind NVARCHAR(40) NULL CONSTRAINT DF_Nodes_MemberKind DEFAULT 'Method',
        RoutePath NVARCHAR(300) NULL
    );
END;
GO

IF OBJECT_ID(N'dbo.Edges', N'U') IS NOT NULL
BEGIN
    DROP TABLE dbo.Edges;
END;
GO

CREATE TABLE dbo.Edges
(
    EdgeId BIGINT IDENTITY(1, 1) NOT NULL
        CONSTRAINT PK_Edges PRIMARY KEY CLUSTERED,
    CallerId NVARCHAR(450) NOT NULL,
    CalleeId NVARCHAR(450) NOT NULL,
    EdgeType NVARCHAR(20) NOT NULL CONSTRAINT DF_Edges_EdgeType DEFAULT 'calls',
    EdgeKey AS CONVERT
    (
        BINARY(32),
        HASHBYTES
        (
            'SHA2_256',
            CONVERT(VARBINARY(MAX), CallerId) + 0x7C + CONVERT(VARBINARY(MAX), CalleeId)
        )
    ) PERSISTED,
    CONSTRAINT UQ_Edges_EdgeKey UNIQUE NONCLUSTERED (EdgeKey),
    CONSTRAINT FK_Edges_Caller FOREIGN KEY (CallerId) REFERENCES dbo.Nodes(MethodId),
    CONSTRAINT FK_Edges_Callee FOREIGN KEY (CalleeId) REFERENCES dbo.Nodes(MethodId)
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'idx_edges_caller')
    CREATE INDEX idx_edges_caller ON dbo.Edges(CallerId);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'idx_edges_callee')
    CREATE INDEX idx_edges_callee ON dbo.Edges(CalleeId);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'idx_nodes_layer')
    CREATE INDEX idx_nodes_layer ON dbo.Nodes(Layer);
GO
