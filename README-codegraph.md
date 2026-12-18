# CodeGraph

CodeGraph builds a Roslyn call/feature graph for one or more .NET solutions in a product.
It stores signatures, types, enums, fields, constants, properties, events, first-party
JavaScript functions, `.cshtml` / `.aspx` views, relationships, locations, summaries, and
body hashes. Method body text is never persisted. Readable fields are encrypted in SQL.

## Share with another machine (recommended)

Give them the **folder** under `publish/CodeGraph` (or `publish/CodeGraph.zip`), not source.
Do **not** ship `appsettings.Local.json` (it has their connection string).

### Recipient prerequisites

| Need | Why |
| --- | --- |
| Windows x64 | Published runtime is `win-x64` |
| SQL Server | Graph storage; login must create DB or use an existing empty catalog |
| Visual Studio 2022+ **or** Build Tools + MSBuild | Indexing SDK-style solutions (any .NET solution) |
| .NET SDK (for `dotnet restore` on solutions) | Before `--full` / `--diff` |
| Cursor (or any MCP host) | To query the graph |

Encryption key is compiled into `CodeGraph.exe`. Recipients never configure it.

### Pack a share zip (maintainer)

```powershell
# From the CodeGraph repo root
.\scripts\Pack-CodeGraphShare.ps1
```

That publishes a **folder** layout (not single-file) and zips it to `publish/CodeGraph.zip`.
Single-file publish breaks Roslyn BuildHost (`BuildHost-netcore` / `BuildHost-net472` must sit next to the exe).

### Recipient setup (or paste the IDE prompt below)

```text
CodeGraph.exe --setup --connection "<sql>" --product "<productId>"
CodeGraph.exe --full --connection "<sql>" --product "<productId>" --source "<sourceId>" --solution "C:/path/App.sln"
```

Repeat `--full` once per solution. Then register **one** MCP server per product:

```json
{
  "mcpServers": {
    "wp-codegraph": {
      "command": "C:/Tools/CodeGraph/CodeGraph.exe",
      "args": [],
      "env": {
        "CODEGRAPH_CodeGraph__ProductId": "wp"
      }
    }
  }
}
```

Reload MCP servers in Cursor after editing `mcp.json`. Stop any running `CodeGraph.exe` before replacing the publish folder.

The zip also contains `SETUP-PROMPT.txt`. Recipients paste that into Cursor Agent. They only type a connection string, a product id, and the `.sln` paths. The same text is in `scripts/SETUP-PROMPT.txt`.

## One executable (local publish)

```powershell
dotnet publish CodeGraph.McpServer -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -p:DebugType=none -p:DebugSymbols=false -o publish/CodeGraph
```

**Never** set `PublishSingleFile=true` for a package others will index with. Keep `BuildHost-*` beside `CodeGraph.exe`.

Modes:

```text
CodeGraph.exe --setup --connection "<sql>" --product "<productId>"
CodeGraph.exe --full  --connection "<sql>" --product "<productId>" --source "<id>" --solution "<sln>"
CodeGraph.exe --diff  --connection "<sql>" --product "<productId>" --source "<id>" --solution "<sln>"
CodeGraph.exe --diff  ... --db-graph "C:/path/codegraph_db.json"
CodeGraph.exe
```

`--db-graph` (or `CodeGraph:EnableDbGraph` + `CodeGraph:DbGraphPath`) imports the RAG database export: `executes` (repository → stored procedure), `reads` (procedure → table), `joins` (table → table). Without it the graph is unchanged.

No args = MCP server (reads `appsettings.Local.json` next to the exe).

Known limits: stored-procedure *text* in `.sql` files is not graph nodes (use rg for SP literals). Private NuGet feeds must restore on the indexing machine.

## Developer path (source repo)

### Prerequisites

- .NET 8 SDK
- Visual Studio 2022+ or Build Tools
- SQL Server

### Schema

For the published exe, `--setup` is enough (creates catalog + tables).

From source, you can still apply `sql/CreateCodeGraph.sql` then `sql/AlterCodeGraph.sql` against the target database. Scripts apply to the **current** database on the connection (they no longer force a database named `CodeGraph`).

Copy `appsettings.json` → `appsettings.Local.json` for local extractor runs. Do not commit credentials.

```powershell
dotnet restore CodeGraph.slnx --source https://api.nuget.org/v3/index.json
dotnet build CodeGraph.slnx
dotnet run --project CodeGraph.Extractor -- --full
```

Empty `Nodes` → full build; otherwise diff. Force: `--diff` / `--full`.

SSMS shows blank plaintext name/path columns; values live in encrypted `Payload`. MCP decrypts on read.

### Task Scheduler

1. Daily trigger → `scripts/Run-CodeGraphDiff.bat`
2. Start in: CodeGraph repo root

## Publish mode (no SQL Server)

`--publish` extracts a solution and writes or uploads the graph in the Forge contract v2 shape. It needs no SQL Server and no encryption key.

```
CodeGraph.exe --publish --solution <sln> --product <id> --source <id>
  [--url <uploadUrl>] [--secret <s> | env CODEGRAPH_UPLOAD_SECRET]
  [--out <file.json>] [--db-graph <json>] [--commits 300] [--allow-partial]
```

- `.sln` and `.slnx` solutions are read. The run prints `Loaded X of Y projects`. When more than 20 percent of the projects fail to load (for example a project that needs a newer .NET SDK), it prints the top reasons and exits with code 3. `--allow-partial` keeps the partial graph.
- At the end it prints one quality line: routes, tables, procedures, and the executes, reads and writes edge counts.
- Stored procedures: every `.sql` file under the solution folder is scanned for `CREATE [OR ALTER] PROCEDURE`. Reads and writes edges to Table nodes come from FROM, JOIN, INSERT, UPDATE, DELETE, MERGE and TRUNCATE (views are expanded to their tables). Dynamic SQL, procedure-to-procedure calls and temp tables are not read. Dapper `Query*` and `Execute*` calls, and `SqlCommand` with `CommandType.StoredProcedure`, give executes edges when the name is a constant, an interpolation of constants, or built from `typeof(T).Name` of a generic base class. Names that code builds at run time are counted in a log line and skipped.
- Data access without EF `DbSet`: `IRepository<T>`, `*Repository<T>`, LinqToDB `ITable<T>` and `GetTable<T>()` make a Table node named after the entity (used only when the solution has no `DbSet` property).
- `--out` writes one JSON file `{meta, nodes, edges, commits}`. It does not upload.
- `--url` uploads signed chunks (at most 2 MiB each, HMAC-SHA256 in `x-codegraph-signature`). A chunk is retried 3 times on 429, 5xx and network errors (2, 4, 8 s).
- Commits come from `git log` (at most 300). The author is the name only. Methods are the nodes that overlap a changed hunk.
- The SQL modes (`--setup`, `--full`, `--diff`, MCP server) read the AES key from `CodeGraph:EncryptionKey` or the env var `CODEGRAPH_ENCRYPTION_KEY`.
- `scripts/mock-upload-server.js` is a local receiver for tests (`node scripts/mock-upload-server.js --secret test-secret`).

## MCP tools

- `find_method` — signature/class/type/member/route/view/JS search (max 50). Hits include `sourceId`
- `get_feature_stack` — feature by layer (max 80)
- `get_callers` / `get_callees` — depth 1–5 (max 100 nodes); callees resolve interfaces; Web follows `http` / `route` / `renders`
- `get_layer_map` — one layer (max 200)
- `get_method_detail` — node + direct callers/callees
- `diff_since` — changelog for `yyyy-MM-dd`

MCP is read-only (no schema or index writes).
