# skaidb — C# / .NET driver

[![CI](https://github.com/porcupin26/skaidb-dotnet/actions/workflows/ci.yml/badge.svg)](https://github.com/porcupin26/skaidb-dotnet/actions/workflows/ci.yml)

The official [skaidb](https://skaidb.org/) driver for .NET: a genuine
[ADO.NET](https://learn.microsoft.com/dotnet/framework/data/adonet/) provider.
`SkaidbConnection`, `SkaidbCommand`, `SkaidbParameter`, `SkaidbDataReader`,
`SkaidbBatch` and `SkaidbFactory` derive from `System.Data.Common`, so the
driver works wherever a `DbConnection` does — `DbProviderFactories`, Dapper,
provider-agnostic data layers. **Pure BCL**: no NuGet dependencies, one source
file, targets `net8.0`.

- Speaks skaidb's binary protocol directly: SCRAM-SHA-256 authentication,
  server-side prepared statements with typed parameters, streaming result
  sets, one-round-trip batches, full type fidelity (`long`, `decimal`, `Guid`,
  `byte[]`, `DateTimeOffset`, arrays, documents).
- Multi-seed failover, transparent reconnect, TLS (including client
  certificate login), connection pooling balanced across the cluster's
  members, stream subscriptions, multiple result sets, transactions that
  run again when the server reports a conflict.

Full documentation: this README, the [`docs/`](docs/) folder
([getting started](docs/getting-started.md) · [ADO.NET](docs/adonet.md) · [API reference](docs/api.md) ·
[types](docs/types.md) · [TLS](docs/tls.md) · [streaming](docs/streaming.md) ·
[pooling](docs/pooling.md)), runnable [`examples/`](examples/), the
[changelog](CHANGELOG.md), the
[wire protocol specification](https://skaidb.org/docs/PROTOCOL.html) and the
[skaidb documentation](https://skaidb.org/docs/).

## Install

The package is `Skaidb`. Until it is on NuGet.org (the publish workflow
pushes every tagged version there as soon as the repository has a NuGet
credential), installs come from the GitHub release: every release at
<https://github.com/porcupin26/skaidb-dotnet/releases> attaches
`Skaidb.X.Y.Z.nupkg` (and the `.snupkg` symbols package). Download it into
a folder and use that folder as a package source:

```sh
V=1.6.0
mkdir -p ~/nuget-local
curl -L -o ~/nuget-local/Skaidb.$V.nupkg \
  https://github.com/porcupin26/skaidb-dotnet/releases/download/v$V/Skaidb.$V.nupkg
dotnet nuget add source ~/nuget-local --name skaidb-local
dotnet add package Skaidb --version $V
```

Or reference the source directly, from a clone or a git submodule:

```sh
git clone https://github.com/porcupin26/skaidb-dotnet.git
dotnet add reference path/to/skaidb-dotnet/Skaidb.csproj
```

(Or just drop `Skaidb.cs` into your project — it has no dependencies.)

## Quick start

```csharp
using Skaidb;

using var conn = new SkaidbConnection(
    "Host=localhost;Port=7000;Username=skaidb;Password=secret;Database=app");
conn.Open();   // TCP connect + SCRAM-SHA-256 handshake

using (var cmd = conn.CreateCommand())
{
    cmd.CommandText = "CREATE TABLE users (PRIMARY KEY (id))";
    cmd.ExecuteNonQuery();
}

using (var cmd = conn.CreateCommand())
{
    cmd.CommandText = "INSERT INTO users (id, name, tags) VALUES (?, ?, ?)";
    cmd.Parameters.Add(1L);
    cmd.Parameters.Add("Ada");
    cmd.Parameters.Add(new[] { "admin" });     // arrays travel as typed parameters
    int affected = cmd.ExecuteNonQuery();      // 1
}

using (var cmd = conn.CreateCommand())
{
    cmd.CommandText = "SELECT id, name FROM users WHERE id = ?";
    cmd.Parameters.Add(1L);
    using var reader = cmd.ExecuteReader();
    while (reader.Read())
        Console.WriteLine($"{reader.GetInt64(0)} {reader.GetString(1)}");
}
```

`SkaidbConnection`, `SkaidbCommand` and `SkaidbDataReader` are `IDisposable`;
wrap them in `using`. Every error the driver raises is a `SkaidbException`.

## Connecting

```csharp
new SkaidbConnection("Host=db1,db2,db3:7001;Port=7000;Username=app;Password=secret;Database=app;Consistency=Quorum;Timeout=10");
new SkaidbConnection(host: "db1", port: 7000, user: "app", password: "secret", database: "app");

var csb = new SkaidbConnectionStringBuilder { Host = "db1,db2", Username = "app", Password = "p;w" };
new SkaidbConnection(csb.ConnectionString);
```

Connection strings are `;`-separated `Key=Value` pairs, keys case-insensitive,
values may be quoted (`Password='a;b'`). `SkaidbConnectionStringBuilder`
parses and builds them with typed properties; an unknown key or an invalid
value is an error (`SkaidbException` from the connection, `ArgumentException`
from the builder).

| Key | Aliases | Default | Meaning |
|---|---|---|---|
| `Host` | `Server`, `Data Source`, `DataSource` | `localhost` | One host or a comma list `a,b:7001,[::1]:7002`: every entry is a seed; one without a port gets `Port`. |
| `Port` | | `7000` | Port for hosts that carry none. |
| `Seeds` | | — | `db1:7000,db2:7000`; an explicit seed list that overrides `Host`/`Port`. Shuffled on every connect. |
| `Username` | `User`, `User Id`, `UserId`, `Uid` | `anonymous` | User name. |
| `Password` | `Pwd` | *(empty)* | Password. Empty means anonymous; mutual authentication is skipped. |
| `Database` | `Db` | — | Selected with `USE` after every (re)connect — it, or the database entered last since (`ChangeDatabase()`, a `USE` statement). |
| `Consistency` | | `Quorum` | `One`, `Quorum` or `All` (or `0`/`1`/`2`); the default for every command. |
| `Timeout` | `Connect Timeout`, `ConnectTimeout` | `10` | Seconds; applies to the connect and to every socket read and write. |
| `Tls`, `TlsCa`, `TlsInsecure`, `TlsServerName` | | | See [TLS](#tls). |
| `TlsClientCert`, `TlsClientKey` | `Tls Client Cert`, `Tls Client Key` | — | PEM client certificate (and key) to present; see [TLS](#tls). |
| `AuthMechanism` | `Auth Mechanism` | `Scram` | `Scram`, or `Certificate`: the TLS client certificate is the login. |

`Open()` is idempotent. `IsOpen` says whether the handshake completed;
`IsUsable` additionally reports that the socket is alive, no stream is in
flight and no transport error is pending. `Close()` releases the socket and
keeps the settings — `Open()` dials again; `Dispose()` is final.

### Seeds and failover

skaidb is leaderless: every node accepts reads and writes, so a seed list is
only "somewhere to land". `Open()` shuffles the seeds and tries them in turn
until one connects and completes the handshake (a node at its connection
ceiling, which drops the handshake, is skipped too; a refused login stops the
walk); if none does it throws `no reachable endpoint in <list>: <last
error>`. The same walk runs again on reconnect (below), so a client survives
the node it was talking to going away. A [pool](#pooling) goes further and
balances its connections across the members.

### TLS

| Setting | Meaning |
|---|---|
| *(none)* | Plaintext. A server with `client_tls = required` refuses this. |
| `Tls=true` | TLS, server certificate verified against the system trust store. |
| `TlsCa=/path/ca.crt` | TLS, certificate verified against this PEM bundle. Implies `Tls`. |
| `TlsInsecure=true` | TLS with **no** certificate verification: encrypts, authenticates nothing. Development only. Implies `Tls`. |
| `TlsServerName` | SNI / name to verify (default `skaidb`). Must match a SAN on the server certificate, which is usually *not* the address you dialled — skaidb's own certificates carry `DNS:skaidb`. |
| `TlsClientCert`, `TlsClientKey` | Present this PEM client certificate (the key may live in the certificate file; then omit `TlsClientKey`). Implies `Tls`. |
| `AuthMechanism=Certificate` | The client certificate IS the login (wire mechanism EXTERNAL): no password is sent, the server maps the certificate's Common Name to a role. Needs `auth.x509_enabled` on the server. `Username`, when given, must equal the CN; left unset, an empty name is sent and the CN decides. |

```csharp
new SkaidbConnection("Seeds=db1:7000,db2:7000;User=app;Password=secret;TlsCa=/etc/skaidb/skai-ca.crt");
new SkaidbConnection("Host=db1;TlsCa=/etc/skaidb/ca.crt;TlsClientCert=/etc/app/app.crt;TlsClientKey=/etc/app/app.key;AuthMechanism=Certificate");
```

More in [docs/tls.md](docs/tls.md).

### Consistency

How many replicas must acknowledge a write or be consulted for a read:
`One`, `Quorum` (the default) or `All`. Per connection, per command, or per
stream:

```csharp
conn.Consistency = SkaidbConsistency.All;              // default for new commands
cmd.Consistency  = SkaidbConsistency.One;              // this command only
foreach (var row in conn.Stream("SELECT ...", SkaidbConsistency.One)) { ... }
```

`ExecuteBatch` uses the command's level.

### Session settings

A session carries, besides its database, three settings that are made with
ordinary statements:

```csharp
using var set = conn.CreateCommand();
set.CommandText = "SET CONSISTENCY ALL";            // every statement of the session runs at ALL,
set.ExecuteNonQuery();                              // whatever level its request carries
set.CommandText = "SET SCAN BUDGET ROWS 100000";    // a statement that would read more is refused:
set.ExecuteNonQuery();                              // `resource limit: scan budget exceeded …`
set.CommandText = "SET SEARCH WAIT ON";             // a write answers once its rows are searchable
set.ExecuteNonQuery();                              // (the same as conn.SetSearchWait(true))
```

`SET CONSISTENCY DEFAULT` (server 0.349 or later), `SET SCAN BUDGET
DEFAULT` and `SET SEARCH WAIT OFF` / `SET SEARCH WAIT DEFAULT` clear them.
The driver notes each such statement the server accepted — a text that is
exactly one `SET CONSISTENCY …`, one `SET SCAN BUDGET …` or one `SET SEARCH
WAIT …`, keywords in any case, an optional `;`, `--` comments skipped — and
keeps the last of each kind; one that ends in `DEFAULT` (or `SET SEARCH WAIT
OFF`) clears what it kept, and one the server refused is not noted. When
the connection [re-dials](#reconnect-and-errors) they are sent again, behind
the `USE` and before the statement that needed the dial — the consistency
override, then the scan budget, then the search wait — so a session
outlives the socket it was set up on. `Close()` ends the session: the next
`Open()` starts one in the connection's `Database` with nothing set.

### Searchable writes (`SET SEARCH WAIT`)

A write answers once it is applied; its rows become searchable through a
full-text search index a moment later. When a search right after a write
must see it, turn the session's search wait on:

```csharp
conn.SetSearchWait(true);                           // SET SEARCH WAIT ON (or await conn.SetSearchWaitAsync(true))
using (var ins = conn.CreateCommand())
{
    ins.CommandText = "INSERT INTO notes (id, body) VALUES (?, ?)";
    ins.Parameters.Add(9L);
    ins.Parameters.Add("hello world");
    ins.ExecuteNonQuery();                          // answers once the row is searchable
}
using (var hits = conn.CreateCommand())
{
    hits.CommandText = "SELECT id FROM notes WHERE MATCH(body, 'hello')";
    using var r = hits.ExecuteReader();             // sees row 9
}
conn.SetSearchWait(false);                          // SET SEARCH WAIT DEFAULT
```

With it on, an `INSERT`, `UPDATE` or `DELETE` outside a transaction answers
only once its rows are searchable (full-text search indexes committed on
the members holding them), up to the statement timeout. A wait that fell
short throws `cluster error: search wait not met: the write is applied, but
N of M members …` — the write **is** applied; do not repeat it. It has no
effect inside a transaction: neither the transaction's writes nor its
`COMMIT` wait. `SetSearchWait(bool)` and the statement are one setting,
kept, sent again and [put back by a pool](#pooling) like the others.

Turn it on only once every member of the cluster runs a skaidb release that
knows `SET SEARCH WAIT`: a re-dialled connection sends it again, a member of
an earlier release refuses it, and with it every statement after it on that
connection.

## Statements

### `SkaidbCommand`

```csharp
using var cmd = conn.CreateCommand();
cmd.CommandText = "UPDATE users SET name = ?, seen = ? WHERE id = ?";
cmd.Parameters.Add("Ada");
cmd.Parameters.Add(DateTimeOffset.UtcNow);
cmd.Parameters.Add(1L);
int n = cmd.ExecuteNonQuery();     // rows affected; 0 for DDL and SELECT
```

| Method | Returns |
|---|---|
| `ExecuteReader()` | a `SkaidbDataReader` over the rows (empty, `FieldCount` 0, for a non-row statement) |
| `ExecuteNonQuery()` | rows affected for INSERT/UPDATE/DELETE, `0` otherwise |
| `ExecuteScalar()` | the first column of the first row, or `null` when there is none (a NULL cell is also `null`) |
| `ExecuteBatch(rows)` | total rows affected, one round-trip; see below |

Statements on one connection are **serialized**: one request/response is in
flight at a time. A second thread running a statement on the same connection
waits for the lock, or — while a stream is open — is refused. Use a
[pool](#pooling) for concurrency.

### Parameters and prepared statements

Three placeholder styles:

| Style | Bound from |
|---|---|
| `?` | `cmd.Parameters` in order: `cmd.Parameters.Add(value)` |
| `@name` | the parameter whose `ParameterName` is `name` or `@name` (exact match first, then case-insensitive): `cmd.Parameters.AddWithValue("@name", value)`; a name may repeat |
| `$1`, `$2`, … | `cmd.Parameters[N-1]`, whatever its name |

The server's prepared statements only know `?`: the driver rewrites `@name`
and `$N` to `?` (outside `'…'` literals, `"…"` identifiers and comments) and
sends the values in placeholder order. One statement uses one style; mixing
`?` with the others is an error, as is an `@name` with no parameter.
`cmd.Parameters.Add(x)` takes a bare value (a positional parameter) or a
`SkaidbParameter`.

With parameters the driver **prepares the statement on the server** (once per
distinct SQL text per connection) and sends the values as **typed binary** —
no string interpolation, no injection surface, and .NET arrays and
dictionaries travel as skaidb `Array` and `Document` values, which have no
SQL literal form. The statement's parameter count must match what you add
(`statement expects N parameters, got M` is thrown before anything is sent).

There is no separate prepare/execute API: preparing is automatic. Statements
the server declines to prepare (DDL, `USE` and other session statements) fall
back to safe client-side quoting of the same `?` parameters, so every
statement kind accepts parameters — except that arrays and documents cannot
be rendered as text. Prepared ids are scoped to a connection and the cache is
dropped on reconnect.

A connection keeps up to 240 statements prepared; the server allows 256 per
connection. When a 241st distinct text arrives, the one used longest ago is
closed on the server and prepared again if it comes back, so any number of
distinct statements can run on one connection and every one of them is
bound typed. A command holds its text, not a server statement: disposing it
releases nothing, and the next command with the same text reuses the
prepared statement. A prepare the server refuses for any other reason than
the statement's kind — `too many prepared statements …` included — is that
statement's error; it is never answered by sending literals.

### `ExecuteBatch(rows)` — many rows, one round-trip

```csharp
var rows = new List<IReadOnlyList<object?>>
{
    new object?[] { 1L, new[] { "a" } },
    new object?[] { 2L, Array.Empty<string>() },
    new object?[] { 3L, new[] { "b", "c" } },
};
cmd.CommandText = "INSERT INTO t (id, tags) VALUES (?, ?)";
long n = cmd.ExecuteBatch(rows);   // 3
```

Runs a prepared statement once per row in a single request and returns the
**total** affected count. Rows **autocommit individually**: on the first
failing row the server answers with an error naming the row index and how
many rows applied before it, and those earlier rows stay applied — so use
idempotent statements. Inside a [transaction](#transactions) the rows are
part of it instead: nobody else sees them before the `COMMIT`, a `ROLLBACK`
undoes them all, and after a failing row the transaction is still open with
the earlier rows in it. Only preparable statements (`SELECT`/`INSERT`/
`UPDATE`/`DELETE`) can be batched; the whole request must fit one 64 MiB
frame. An empty list returns 0 without a round-trip.

### Multiple result sets

A `CALL` of a procedure whose body runs `EMIT <select>` answers with every
emitted set plus the call's final result. The reader starts on the first
set; `NextResult()` advances:

```csharp
cmd.CommandText = "CALL report()";
using var r = cmd.ExecuteReader();
do
{
    while (r.Read()) { ... }
} while (r.NextResult());
```

### Transactions

A transaction is SQL sent on **one connection**: `BEGIN`, the statements,
then `COMMIT` or `ROLLBACK`; outside one, every statement autocommits.
`conn.Transaction(body)` runs one and returns the body's value:

```csharp
long left = conn.Transaction(c =>
{
    using var cmd = c.CreateCommand();
    cmd.CommandText = "UPDATE stock SET n = n - 1 WHERE item = ?";
    cmd.Parameters.Add("widget");
    cmd.ExecuteNonQuery();
    cmd.CommandText = "SELECT n FROM stock WHERE item = ?";
    return (long)cmd.ExecuteScalar()!;
});
conn.Transaction(c => { ... }, attempts: 5, begin: "BEGIN ATOMIC PARTITION (tenant_id = 't1')");
pool.Transaction(c => { ... });      // one checked-out connection, start to finish
```

It sends `BEGIN` — or the `begin` text, as given: a **cluster** refuses
plain `BEGIN` and takes `BEGIN ATOMIC` or `BEGIN ATOMIC PARTITION (col =
lit)` — calls the body with the connection, and sends `COMMIT`. An exception
out of the body sends `ROLLBACK` and is rethrown unchanged, whatever the
`ROLLBACK` itself answers. If the opening statement is refused, its error is
thrown and the body never runs.

A standalone server refuses a `COMMIT` when another writer changed a row
the transaction writes after its `BEGIN`: nothing is applied and the
transaction is over. That error — any server error whose message starts
with `transaction conflict:`, from whichever call received it — is thrown as
a `SkaidbTransactionConflictException`, a `SkaidbException` like every other
statement error, and the connection stays usable. `Transaction()` answers it
by running the whole transaction again from `BEGIN`, at once, up to
`attempts` runs in all (default 3; below 1 is an
`ArgumentOutOfRangeException`), and throws the conflict if the last run is
refused too. So **the body may run more than once**: it must be safe to
repeat, and should do nothing outside the database that a second run would
do again. Only a refused `COMMIT` is retried: any other `COMMIT` error is
thrown as it is, with no `ROLLBACK` after it (a failed `COMMIT` has ended
the transaction), and so is every error out of the body, a conflict
included. What counts as a conflict is under "BEGIN, COMMIT, ROLLBACK" in
the [query syntax reference](https://skaidb.org/docs/query_syntax.html).

The body is synchronous, like the driver's I/O: one that returns a task (an
`async` lambda) is refused with an `ArgumentException` before anything is
sent, because the `COMMIT` would go out when the lambda returned its task,
not when it finished. `pool.Transaction(…)` holds one connection for every
attempt and returns it afterwards; the body uses the connection it is
handed, never the pool. A transport failure is the usual connection error
and is not retried — inside `Transaction()` that includes a connection the
server closed between two statements, where the next statement throws
instead of re-dialing. A body cannot reconnect its way past that either:
`Open()` inside it throws the same error, since the connection it would
dial never saw the `BEGIN`.

A [`Stream()`](docs/streaming.md) the body starts must be finished or
disposed in the body. One it leaves open holds the connection, so neither
`COMMIT` nor `ROLLBACK` can be sent: `Transaction()` throws — the body's
exception, else `connection is busy streaming: …` — and closes the socket,
which ends the transaction on the server. Nothing was committed; the
stream is over with its socket, and the connection re-dials on its next
statement.

Written by hand, two rules matter. **One connection for the whole
transaction**: with a pool, check one out and keep it. **Stop if `BEGIN`
fails**: otherwise every statement after it autocommits on its own.

The driver follows a transaction written this way as it follows the
helper's. A statement the server accepted whose first word is `BEGIN`
opens it; a statement that is exactly `COMMIT [TRANSACTION]` or `ROLLBACK
[TRANSACTION]` ends it once the server has answered — with success or
with an error, since a refused `COMMIT` has ended the transaction too.
While it is open the connection is **not replaced**. If it is lost, the
statement under which it is lost throws the transport error and every
statement after it throws `connection lost inside a transaction: …`
without being sent: a new connection has no transaction open and would
apply them one by one. The application then ends the transaction, and the
driver answers for a server that has nothing of it left:

- `ROLLBACK` succeeds and is not sent — the server discarded the
  transaction with the connection;
- `COMMIT` throws `connection lost inside a transaction: nothing was
  committed …` and is not sent. Only when the connection was lost under
  the `COMMIT` itself does it throw `connection lost under COMMIT: the
  outcome is unknown …`: the server may have applied it before its reply
  went missing.

After either one the next statement [re-dials](#reconnect-and-errors) as
usual. `Close()` ends a transaction with its session.

```csharp
static void Run(SkaidbConnection c, string sql)
{
    using var cmd = c.CreateCommand();
    cmd.CommandText = sql;
    cmd.ExecuteNonQuery();
}

Run(conn, "BEGIN");                  // throws if refused: nothing below runs
try
{
    Run(conn, "UPDATE accounts SET balance = balance - 100 WHERE id = 1");
    Run(conn, "UPDATE accounts SET balance = balance + 100 WHERE id = 2");
}
catch
{
    try { Run(conn, "ROLLBACK"); } catch (SkaidbException) { }   // the first error is the one to report
    throw;
}
Run(conn, "COMMIT");                 // a SkaidbTransactionConflictException here: run it all again
```

There is no `DbTransaction` object: `BeginTransaction()` throws
`NotSupportedException`, and so does setting a non-null
`DbCommand.Transaction`.

## ADO.NET

The driver is a registered-style ADO.NET provider. Register the factory once
at startup to resolve it by name:

```csharp
using System.Data.Common;
using Skaidb;

DbProviderFactories.RegisterFactory(SkaidbFactory.ProviderInvariantName, SkaidbFactory.Instance);   // "Skaidb"

DbProviderFactory factory = DbProviderFactories.GetFactory("Skaidb");
using DbConnection conn = factory.CreateConnection()!;
conn.ConnectionString = "Host=db1,db2;Username=app;Password=secret;Database=app";
conn.Open();
```

- `SkaidbConnection : DbConnection`, `SkaidbCommand : DbCommand`,
  `SkaidbParameter : DbParameter`, `SkaidbParameterCollection`,
  `SkaidbDataReader : DbDataReader` (`GetFieldValue<T>`, `GetSchemaTable()`,
  `NextResult()`, `RecordsAffected`), `SkaidbConnectionStringBuilder`,
  `SkaidbFactory : DbProviderFactory`, and `SkaidbBatch : DbBatch`.
- **Dapper** works as-is: `conn.Query<User>("SELECT id, name FROM users
  WHERE id = @id", new { id = 1L })`.
- **`DbBatch`**: consecutive batch commands with the same parameterised
  statement go to the server as ONE `OP_EXECUTE_BATCH` round-trip; anything
  else runs one statement at a time, in order. A merged command reports
  `RecordsAffected` -1 (the server returns only the run's total, which
  `ExecuteNonQuery()` sums).
- **Async**: the driver's I/O is synchronous, so the `…Async` methods are
  the ADO.NET base implementations (they complete synchronously).
- **Errors**: `SkaidbException` derives from `DbException`.

Details in [docs/adonet.md](docs/adonet.md).

## Streaming large results — `conn.Stream(sql, parameters?, consistency?)`

`ExecuteReader()` buffers the whole result; a large scan is also bounded by
the server's scan budgets. `Stream()` asks the server to deliver the rows in
chunks and yields them one at a time, holding one chunk in memory:

```csharp
foreach (object?[] row in conn.Stream("SELECT id, v FROM readings"))
    Process((long)row[0]!, (double)row[1]!);
Console.WriteLine(string.Join(",", conn.StreamColumns));   // set once the header arrives
```

The server executes a plain `SELECT` page by page, and no scan budget
applies to a streamed page (server ≥ 0.330; `EXPLAIN` says whether a
statement pages, and the rules are under "Streamed queries" in the
[query syntax reference](https://skaidb.org/docs/query_syntax.html)).

A list of values binds the statement's `?` placeholders in order, typed —
the values `cmd.Parameters` takes ([types](docs/types.md)) — and a
consistency stays the last argument:

```csharp
foreach (var row in conn.Stream("SELECT id, ts, body FROM events WHERE ts >= ? AND ts < ?", [start, end]))
    Export(row);
foreach (var row in conn.Stream("SELECT id FROM events WHERE kind = ?", new object?[] { "click" }, SkaidbConsistency.One))
    Count(row);
```

Parameters need a server ≥ 0.330: an older one answers `server does not
support parameterised streaming (skaidb >= 0.330): …` and the connection
stays usable. A stream without parameters works against every server.

A non-row statement streamed this way yields nothing (`conn.StreamAffected`
then holds a mutation's count). A `CALL` whose body `EMIT`s result sets is
answered with all of them in one frame even when streamed: the enumeration
yields the first set's rows, and `conn.StreamResultSets` is the reader
`ExecuteReader()` would return, `NextResult()` walking every set. An error before any row
is an ordinary statement error; an error partway through (a node dying
mid-scan, a scan budget tripping) is thrown after the rows already yielded,
which are valid.

### The abandon rule

**The connection is busy for the whole stream, and disposing the enumerator
is what frees it.** `foreach` disposes on every exit — `break`, `return`, an
exception. On an early exit the driver reads the rest of the result out (up
to 64 frames) so the socket is left at a request boundary; past that it drops
the connection instead, and the next statement transparently reconnects.
Either way the next statement reads its own reply.

A hand-rolled `GetEnumerator()` that is merely dropped half-read is disposed
by nobody — .NET runs no iterator `finally` at collection time — and that
connection stays busy for as long as its socket is open: `IsUsable` is
false, a pool discards it, and every statement on it throws `connection is
busy streaming`. (`Close()` ends the stream with the socket.) Always
enumerate to the end or dispose:

```csharp
using var it = conn.Stream("SELECT ...").GetEnumerator();
if (it.MoveNext()) { var first = it.Current; ... }
// Dispose() releases the connection
```

More in [docs/streaming.md](docs/streaming.md).

## Following a stream — `conn.Subscribe(name, after?, pollMs?)`

For tables with a `CREATE STREAM`, `Subscribe()` yields the stream's events as
they arrive, forever:

```csharp
foreach (var ev in conn.Subscribe("big_orders", after: lastSeenId, pollMs: 500))
{
    // ev = StreamEvent(Id, Op, Key, Ts, Doc)
    Save(ev.Id);      // pass it back as `after` to resume exactly here
}
```

It polls the stream's log (`_stream_<name>`) with a keyset cursor, 500 events
per page; `Id` is the position — an opaque **string** that sorts in log order
(`"00000001789857620741-0000000000-0902800000000000000100"`), not a number,
so `after` takes a saved `Id` or `null`. To stop, `break` out of the loop (or
dispose the enumerator); the connection is idle between polls, so a stop takes
effect within `pollMs`. For push delivery subscribe to `$stream/<db>/<name>`
with any MQTT client instead — the events are identical.

## Pooling

```csharp
using var pool = new SkaidbConnectionPool(
    "Seeds=h1:7000,h2:7000;User=app;Password=secret;Database=app", maxsize: 8);

long n = pool.WithConnection(c =>
{
    using var cmd = c.CreateCommand();
    cmd.CommandText = "SELECT count(*) FROM t";
    return (long)cmd.ExecuteScalar()!;
});

var conn = pool.Acquire();
try { ... } finally { pool.Release(conn); }
```

`maxsize` (default 10) bounds the connections kept **idle**, not the number
checked out: a burst opens extras and the surplus is disposed on release.
`Acquire()` validates an idle connection before handing it out and discards
one the server closed meanwhile; `Release()` disposes a broken connection
instead of pooling it. Pooled connections inherit TLS and the session
database from the connection string, whose seeds are the pool's starting
members.

Every borrower gets the pool's own session: the connection string's
`Database` (`default` when it names none), no consistency override, no scan
budget, no search wait, no transaction open. What a borrower did to its
session — `USE`, `SET CONSISTENCY`, `SET SCAN BUDGET`, `SET SEARCH WAIT ON`
(or `SetSearchWait(true)`), a `BEGIN` it did not end — lasts for its
checkout: `Release()` puts the session back (`ROLLBACK`, `USE`, `SET SCAN
BUDGET DEFAULT`, `SET SEARCH WAIT DEFAULT`, `SET CONSISTENCY DEFAULT`, only
the ones needed: a borrower that turned the search wait on and off again
costs nothing), or disposes the connection when it cannot.

Do not return a `Stream()` enumerable out of `WithConnection`: it
is lazy, and the connection would go back to the pool before the first row
is read. `pool.Transaction(body)` runs a [transaction](#transactions) on one
checked-out connection.

The pool balances across members by the rules every skaidb driver shares
([PROTOCOL.md §6.1](https://skaidb.org/docs/PROTOCOL.html#61-balancing-a-pool-across-members)):

```csharp
using var pool = new SkaidbConnectionPool(
    "Seeds=h1:7000,h2:7000,h3:7000;User=app;Password=secret;Database=app",
    new SkaidbPoolOptions
    {
        MaxSize = 8,
        LoadBalancing = SkaidbLoadBalancing.LeastLatency,   // Random (default) | RoundRobin | LeastLatency
        Discover = true,                                     // members from SHOW ENDPOINTS
        ReadYourWrites = TimeSpan.FromSeconds(2),            // with Acquire(affinity)
    });
long notes = pool.WithConnection(userId, c =>            // sees userId's last write
{
    using var cmd = c.CreateCommand();
    cmd.CommandText = "SELECT count(*) FROM notes WHERE owner = ?";
    cmd.Parameters.Add(userId);
    return (long)cmd.ExecuteScalar()!;
});
foreach (var m in pool.Members()) Console.WriteLine($"{m.Endpoint} {m.State} {m.Latency}");
```

`LoadBalancing` picks the member for each checkout, `Discover` learns the
members from the cluster (resyncing ones get no new connections), a member
with repeated transport failures or a latency far above the others' is
ejected and re-probed in the background (the last usable one never is),
`IdleOrder = SkaidbIdleOrder.Fifo` keeps every idle connection in use, and
`ReadYourWrites` sends checkouts under the same affinity key to the member
that took the key's last write. More in [docs/pooling.md](docs/pooling.md).

## Reconnect and errors

Every error the driver raises is a `SkaidbException` (a `DbException`).

- **Statement errors** (`SELECT 1 FROM no_such_table` →
  `table "no_such_table" does not exist`, a parse error, a constraint
  violation) throw; the connection stays usable. Note that an unknown bare
  column name in a select list is *not* an error on the server: `SELECT nope
  FROM t` returns a column `nope` of NULLs.
- A **transaction conflict** (a server error starting with `transaction
  conflict:`, the answer to a refused `COMMIT`) is a statement error with
  its own type, `SkaidbTransactionConflictException`: see
  [Transactions](#transactions). It is the one error whose
  `DbException.IsTransient` is true — run the transaction again, not just
  the `COMMIT`.
- **Transport errors** throw `read failed: …` / `write failed: …` /
  `connection closed by server` from the in-flight statement and mark the
  connection *broken*, not closed: `IsOpen` stays true, `IsUsable` turns
  false. Its socket is closed there and then, so a server that is still on
  the other end — a read that timed out — drops the session and whatever
  transaction a `BEGIN` opened on it. The next statement **re-dials** (through
  the seed walk), re-authenticates, re-sends the Hello frame, restores the
  session and clears the prepared-statement cache. The session is its
  database — the connection string's `Database`, or the one entered last
  since, with `ChangeDatabase()` or with a `USE` statement the server
  accepted — and the settings made with `SET CONSISTENCY …`, `SET SCAN
  BUDGET …` and `SET SEARCH WAIT ON` statements ([Session
  settings](#session-settings)): the driver sends `USE`, then the
  consistency override, then the scan budget, then the search wait, before
  the statement. If one of them is refused on the new connection the
  statement fails with that error and is not sent: it never runs in another
  database, at another consistency, past a limit or without the search wait
  the application set. A
  session whose database was dropped is left with `USE`: a `USE` statement
  (or `ChangeDatabase()`) is sent on the new connection without first
  entering the database it leaves.
  Because the failed statement *may* have executed, the driver never
  retries it for you: retry a write only if it is idempotent.
- A connection the server closed while it sat **idle** — a restart, a
  failover, an idle timeout — is detected before the next statement is
  sent, so that statement simply re-dials and runs: nothing was in flight,
  so nothing is ambiguous and no error reaches the application. The driver
  looks at the socket before every statement (a zero-timeout poll, no round
  trip; under TLS the transport socket): the end of the stream, a reset or
  bytes nobody asked for all mean the connection is dead. A pool looks the
  same way before it hands a connection out. The exception is inside a
  transaction — `conn.Transaction()`'s, or one begun with a `BEGIN`
  statement — where that statement throws instead: the new connection
  would not be in the transaction ([Transactions](#transactions)).
- A **re-dial that fails** — the server is still down — throws its error
  (`no reachable endpoint in …`) from the statement that tried it and leaves
  the connection broken, so each statement dials again and the first one
  after the server is back runs.
- **Protocol desync** (an unexpected frame in a stream, or a frame over the
  64 MiB limit, `frame too large: …`): the driver drops the connection
  (`IsUsable` → false) rather than hand the next caller a misaligned reply,
  and the next statement reconnects.
- `Close()` releases the socket and `Open()` dials again; `Dispose()` is
  terminal: a disposed connection never reconnects (`ObjectDisposedException`).

Common messages: `connect failed: …`, `connect to … timed out`, `no reachable
endpoint in …`, `authentication denied: …`, `server signature mismatch
(mutual auth failed)`, `server does not support streaming: …`, `statement
expects N parameters, got M`, `more placeholders than parameters`, `cannot
bind value of type …`, `cannot bind NaN/Infinity`, `connection is busy
streaming: …`, `unknown connection string key: …`.

## Type mapping

| skaidb | .NET (results, `GetValue`) | Bind (parameters) |
|---|---|---|
| Null | `DBNull.Value` (`IsDBNull(i)` true) | `null`, `DBNull.Value` |
| Bool | `bool` | `bool` |
| Int (i64) | `long` | `sbyte`…`long`, `ulong`/`BigInteger` when they fit |
| Float | `double` | `float`, `double` (NaN/Infinity refused) |
| Decimal | `decimal`; a `string` when it exceeds 96 bits or scale 28 | `decimal`, out-of-range `ulong`/`BigInteger` (as scale 0) |
| String | `string` | `string`, `char` |
| Bytes | `byte[]` | `byte[]` |
| Uuid | `Guid` | `Guid` |
| Timestamp | `DateTimeOffset` (UTC, millisecond precision) | `DateTimeOffset`, `DateTime` (Unspecified kind is taken as UTC) |
| Array | `object?[]` (nested values follow this table) | any `IEnumerable` (except `string`/`byte[]`/dictionaries) |
| Document | `Dictionary<string, object?>`, keys in the server's order (sorted by key, not the order you inserted them) | any `IDictionary` with `string` keys |

Typed getters: `GetBoolean`, `GetInt16`, `GetInt32`, `GetInt64`,
`GetFloat`, `GetDouble`, `GetDecimal`, `GetString`, `GetGuid`,
`GetDateTime` (UTC), `GetDateTimeOffset`, `GetBytes`, `GetFieldValue<T>`,
`GetValue`, `this[int]`, `this[string]`; they throw `SkaidbException` on a
NULL cell (`GetFieldValue<T>` returns `null` for a nullable `T`). In the client-side fallback (unpreparable statements) a
`DateTimeOffset` renders as its epoch milliseconds, a `byte[]` as a hex
string, and arrays/documents cannot be bound at all. Details in
[docs/types.md](docs/types.md).

## Client identification

After authenticating, the driver sends a Hello frame that fills the server's
`drivers` table: `client_name` `dotnet`, `client_version` = this package's
version (`SkaidbConnection.DriverVersion`, read from the assembly's
informational version, which the build derives from the single `<Version>` in
`Skaidb.csproj`). Servers that predate the frame answer with an error the
driver ignores.

```sql
SELECT client_name, client_version FROM drivers;   -- dotnet | 1.6.0
```

## Compatibility

- **.NET** 8.0 or newer. No build step beyond the SDK, no native code.
- **Server**: any skaidb. Prepared statements need server ≥ 0.17.0 (older
  servers get the client-side fallback automatically), `ExecuteBatch` ≥
  0.87.0, `Stream()` a server with the streaming opcode (an older one answers
  `server does not support streaming`) and `Stream()` with parameters a
  server ≥ 0.330 (an older one answers `server does not support
  parameterised streaming`), multiple result sets a server with
  `EMIT`, the `drivers` row a server ≥ 0.203.0, pool discovery
  (`SkaidbPoolOptions.Discover`) a server ≥ 0.327 (an older one leaves the
  pool on its seeds), a `COMMIT` refused for a conflict
  (`SkaidbTransactionConflictException`) a standalone server ≥ 0.346, `SET
  CONSISTENCY DEFAULT` a server ≥ 0.349 (on an older one a pooled connection
  whose borrower set a consistency override is closed instead of kept), `SET
  SEARCH WAIT` and `SetSearchWait()` a server ≥ 0.362 on every member (an
  older one refuses it, and nothing is noted).
- **Wire protocol**: <https://skaidb.org/docs/PROTOCOL.html>.

## Conformance

`tests/Skaidb.Tests/ConformanceTests.cs` runs skaidb's shared wire-protocol
conformance suite: `conformance/vectors.json`, generated from the server's
reference encoders and vendored byte-identical from
<https://skaidb.org/conformance/vectors.json> (contract in
[conformance/README.md](conformance/README.md); CI fails when the vendored
copy differs from the published one). It checks every value vector through
the driver's decoder and encoder, the SCRAM computations, the auth outcomes
(including a forged server signature, which must fail the connect), and
every case through the public API against a scripted fake server that
verifies the client proof independently and replays the reference bytes.

Nothing is skipped by call method: `query`, `query_stream` (with
`call.params`, through the parameterised `Stream()`), `execute_prepared`,
`execute_batch` and `sequence` all run. One value is
checked only one way: `decimal_wide` (31 digits) decodes to its documented
form, a decimal string, but has no bindable .NET value, so its encode is
skipped.

## Development

```sh
dotnet build Skaidb.sln -c Release
dotnet test tests/Skaidb.Tests          # xunit, in-process fake server, no skaidb needed (~1 s)
dotnet pack Skaidb.csproj -c Release    # the NuGet package
SKAIDB_LIVE=127.0.0.1:7000 SKAIDB_USER=u SKAIDB_PASSWORD=p SKAIDB_DATABASE=app \
  dotnet run --project tests/Live       # end to end against a real node (skips without SKAIDB_LIVE)
dotnet run --project examples/Basic -- host 7000 user password database
```

CI builds and tests on .NET 8 for every push and pull request and checks that
the Hello version equals the package version. Tagging `vX.Y.Z` runs the
publish workflow (`.github/workflows/publish.yml`): it refuses a tag that
differs from `<Version>`, builds and tests, packs `Skaidb.X.Y.Z.nupkg` and
the `Skaidb.X.Y.Z.snupkg` symbols package, pushes both to NuGet.org and
creates a GitHub Release with both attached. The NuGet.org credential is
either the `NUGET_API_KEY` repository secret (an API key from nuget.org) or
the `NUGET_USER` secret with a Trusted Publishing policy on nuget.org for
`publish.yml` (a short-lived key from the job's OIDC token, nothing to
rotate); with neither, the push is skipped with a notice and the release
asset is the install channel. The package declares its license as the packed
`LICENSE` file rather than an SPDX expression: nuget.org only accepts OSI- or
FSF-approved licenses in an expression, and SSPL-1.0 is neither.

## License

[SSPL-1.0](LICENSE).
