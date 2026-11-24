using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TsiaCoach.WebApi.EndPoints;
using TsiaCoach.WebApi.PlaygroundEvents;
using TsiaCoach.WebApi.Response;
using Turso.Serverless.Client;

namespace TsiaCoach.WebApi.Tests;

internal sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset now = start;

    public override DateTimeOffset GetUtcNow() => now;

    public void Advance(TimeSpan by) => now += by;
}

/// <summary>
/// Set TSIA_TEST_TURSO_URL to a disposable test database to run the remote store contract.
/// Never point it at a database anything else uses: the contract tests add and delete their own rows,
/// and the migration tests drop the <c>source</c> column from playground_sessions, which erases every
/// app's labels in that database before the backfill relabels them all. The migration tests therefore
/// refuse to run unless the URL's host is loopback (127.0.0.1, localhost or ::1), for example a local
/// <c>ghcr.io/tursodatabase/libsql-server</c> container; against any other host they are skipped.
/// The migration tests take the shared table back to its old shape, so the class runs one test at a time.
/// </summary>
[NotInParallel(nameof(PlaygroundEventStoreTests))]
public sealed class PlaygroundEventStoreTests
{
    private static readonly HttpClient DatabaseHttpClient = new();
    private static readonly JsonElement EmptyData = JsonDocument.Parse("{}").RootElement.Clone();

    internal static PlaygroundEventRecord Event(
        string sessionId,
        long seq,
        string type = "tile.moved",
        string outcome = "applied",
        string? reason = null,
        string? id = null,
        DateTimeOffset? at = null) => new(
            id ?? Guid.NewGuid().ToString("D"),
            sessionId,
            "algebra-tiles",
            seq,
            at ?? DateTimeOffset.UnixEpoch.AddSeconds(seq),
            null,
            type,
            outcome,
            reason,
            EmptyData,
            null,
            DateTimeOffset.UnixEpoch);

    // A source no other test uses, so tests that share the Turso database cannot see each other's sessions.
    private static string NewSource() => "test-" + Guid.NewGuid().ToString("N");

    private static IPlaygroundEventStore Store(string kind, TimeProvider? time = null, string? source = null) =>
        Stores(kind, time, source ?? NewSource()).Single();

    /// <summary>One store per source, all over the same database.</summary>
    private static IPlaygroundEventStore[] Stores(string kind, TimeProvider? time, params string[] sources)
    {
        time ??= TimeProvider.System;
        if (kind == "memory")
        {
            InMemoryPlaygroundEventStore first = new(time, sources[0]);
            return [first, .. sources.Skip(1).Select(first.WithSource)];
        }

        return sources.Select(source => (IPlaygroundEventStore)TursoStore(source, time)).ToArray();
    }

    private static PlaygroundEventOptions TursoStoreOptions(string? source)
    {
        string? url = Environment.GetEnvironmentVariable("TSIA_TEST_TURSO_URL");
        Skip.Unless(!string.IsNullOrWhiteSpace(url), "Set TSIA_TEST_TURSO_URL to a disposable Turso test database.");
        return new PlaygroundEventOptions
        {
            Store = "Turso",
            Source = source,
            Turso = new TursoOptions { Url = url, AuthToken = Environment.GetEnvironmentVariable("TSIA_TEST_TURSO_TOKEN") },
        };
    }

    private static TursoConnectionFactory TursoConnections() =>
        new(DatabaseHttpClient, Options.Create(TursoStoreOptions(source: null)));

    private static TursoPlaygroundEventStore TursoStore(string source, TimeProvider? time = null)
    {
        var options = Options.Create(TursoStoreOptions(source));
        return new TursoPlaygroundEventStore(new TursoConnectionFactory(DatabaseHttpClient, options), time ?? TimeProvider.System, options);
    }

    private static async Task<bool> HasSourceColumn(TursoServerlessConnection connection) =>
        (await connection.ExecuteAsync("SELECT name FROM pragma_table_info('playground_sessions')", []))
            .Rows.Any(row => (string?)row[0] == "source");

    /// <summary>True only for a database server on this machine: 127.0.0.1, localhost or ::1.</summary>
    internal static bool IsLoopbackDatabase(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out Uri? parsed) && parsed.Host.Length > 0 && parsed.IsLoopback;

    /// <summary>
    /// Takes playground_sessions back to the shape it had before the source column, keeping its rows.
    /// Destructive to the whole database, so it skips the test unless the test URL is a loopback address.
    /// </summary>
    private static async Task<TursoConnectionFactory> OldShapeDatabase()
    {
        TursoConnectionFactory connections = TursoConnections();
        // Dropping the column erases every app's source labels, and the backfill then relabels all of
        // them. Only ever do that to a server on this machine, never to a database a URL could share.
        Skip.Unless(
            IsLoopbackDatabase(Environment.GetEnvironmentVariable("TSIA_TEST_TURSO_URL")),
            "The migration tests drop the source column, so they run only when TSIA_TEST_TURSO_URL is a loopback address (127.0.0.1, localhost or ::1).");
        // Any store operation creates the tables when the database is new.
        await TursoStore(NewSource()).FindSessionAsync(Guid.NewGuid().ToString("N"));
        await using var connection = connections.CreateConnection();
        await connection.ExecuteAsync("DROP INDEX IF EXISTS ix_playground_sessions_source", []);
        await connection.ExecuteAsync("ALTER TABLE playground_sessions DROP COLUMN source", []);
        await Assert.That(await HasSourceColumn(connection)).IsFalse();
        return connections;
    }

    [Test]
    [Arguments("memory")]
    [Arguments("turso")]
    public async Task Append_IgnoresRepeatedEventIds(string kind)
    {
        IPlaygroundEventStore store = Store(kind);
        PlaygroundSession session = await store.StartAsync(new StartPlaygroundSession("algebra-tiles"));
        PlaygroundEventRecord first = Event(session.Id, 0);

        AppendPlaygroundEventsResult initial = await store.AppendAsync(session.Id, [first, Event(session.Id, 1)]);
        AppendPlaygroundEventsResult retried = await store.AppendAsync(session.Id, [first, first]);

        await Assert.That(initial.Accepted).IsEqualTo(2);
        await Assert.That(retried.Accepted).IsEqualTo(0);
        await Assert.That(retried.Duplicates).IsEqualTo(2);
        await Assert.That((await store.ReadAsync(session.Id)).Count).IsEqualTo(2);
        await store.DeleteSessionAsync(session.Id);
    }

    [Test]
    [Arguments("memory")]
    [Arguments("turso")]
    public async Task Append_EnforcesCapacityAcrossConcurrentBatchesAndDuplicateRetries(string kind)
    {
        IPlaygroundEventStore store = Store(kind);
        PlaygroundSession session = await store.StartAsync(new StartPlaygroundSession("algebra-tiles"));
        try
        {
            int capacity = PlaygroundEventLimits.MaxEventsPerSession;
            PlaygroundEventRecord[] initial = Enumerable.Range(0, capacity - 1)
                .Select(seq => Event(session.Id, seq)).ToArray();
            foreach (var batch in initial.Chunk(PlaygroundSessionEndpoints.MaxEventsPerBatch))
            {
                await Assert.That((await store.AppendAsync(session.Id, batch)).Accepted).IsEqualTo(batch.Length);
            }

            PlaygroundEventRecord left = Event(session.Id, capacity);
            PlaygroundEventRecord right = Event(session.Id, capacity + 1);
            var oversized = await store.AppendAsync(session.Id, [initial[0], left, right]);
            await Assert.That(oversized).IsEqualTo(new AppendPlaygroundEventsResult(
                AppendPlaygroundEventsResultKind.SessionFull, Accepted: 0, Duplicates: 1));

            var results = await Task.WhenAll(
                store.AppendAsync(session.Id, [initial[0], left]),
                store.AppendAsync(session.Id, [initial[0], right]));
            await Assert.That(results.Count(result => result.Kind == AppendPlaygroundEventsResultKind.SessionFull)).IsEqualTo(1);
            await Assert.That(results.Sum(result => result.Accepted)).IsEqualTo(1);
            await Assert.That(results.Sum(result => result.Duplicates)).IsEqualTo(2);

            var last = (await store.ReadAsync(session.Id, sinceSeq: capacity - 2)).Single();
            var retry = await store.AppendAsync(session.Id, [last, last, initial[0]]);
            await Assert.That(retry).IsEqualTo(new AppendPlaygroundEventsResult(
                AppendPlaygroundEventsResultKind.Appended, Accepted: 0, Duplicates: 3));
        }
        finally
        {
            await store.DeleteSessionAsync(session.Id);
        }
    }

    [Test]
    [Arguments("memory")]
    [Arguments("turso")]
    public async Task Read_OrdersBySeqAcrossOutOfOrderBatches(string kind)
    {
        IPlaygroundEventStore store = Store(kind);
        PlaygroundSession session = await store.StartAsync(new StartPlaygroundSession("algebra-tiles"));

        await store.AppendAsync(session.Id, [Event(session.Id, 2), Event(session.Id, 3)]);
        await store.AppendAsync(session.Id, [Event(session.Id, 0), Event(session.Id, 1)]);

        await Assert.That((await store.ReadAsync(session.Id)).Select(record => record.Seq))
            .IsEquivalentTo(new long[] { 0, 1, 2, 3 });
        await Assert.That((await store.ReadAsync(session.Id, sinceSeq: 1)).Select(record => record.Seq))
            .IsEquivalentTo(new long[] { 2, 3 });
        await store.DeleteSessionAsync(session.Id);
    }

    [Test]
    [Arguments("memory")]
    [Arguments("turso")]
    public async Task RoundTrip_KeepsEveryField(string kind)
    {
        IPlaygroundEventStore store = Store(kind);
        PlaygroundSession session = await store.StartAsync(new StartPlaygroundSession("algebra-tiles", Consent: "granted"));
        using JsonDocument data = JsonDocument.Parse("""{"term":"x","delta":{"x":1,"y":-2}}""");
        PlaygroundEventRecord original = new(
            Guid.NewGuid().ToString("D"), session.Id, "algebra-tiles", 7,
            DateTimeOffset.FromUnixTimeMilliseconds(1_763_600_000_123), "0123456789abcdef0123456789abcdef",
            "tile.moved", "rejected", "Keep tiles inside the board without overlapping.", data.RootElement.Clone(),
            new Dictionary<string, int> { ["x"] = 2, ["tiles"] = 3 }, DateTimeOffset.FromUnixTimeMilliseconds(1_763_600_001_000));

        await store.AppendAsync(session.Id, [original]);
        PlaygroundEventRecord stored = (await store.ReadAsync(session.Id)).Single();
        PlaygroundSession? found = await store.FindSessionAsync(session.Id);

        await Assert.That(found?.Consent).IsEqualTo("granted");
        await Assert.That(stored.At).IsEqualTo(original.At);
        await Assert.That(stored.TraceId).IsEqualTo(original.TraceId);
        await Assert.That(stored.Reason).IsEqualTo(original.Reason);
        await Assert.That(stored.Data.GetRawText()).IsEqualTo(original.Data.GetRawText());
        await Assert.That(stored.SceneSummary!["tiles"]).IsEqualTo(3);
        await store.DeleteSessionAsync(session.Id);
    }

    [Test]
    [Arguments("memory")]
    [Arguments("turso")]
    public async Task Append_UnknownSessionIsRefused(string kind)
    {
        IPlaygroundEventStore store = Store(kind);
        string missing = Guid.NewGuid().ToString("N");

        AppendPlaygroundEventsResult result = await store.AppendAsync(missing, [Event(missing, 0)]);

        await Assert.That(result.Kind).IsEqualTo(AppendPlaygroundEventsResultKind.UnknownSession);
    }

    [Test]
    [Arguments("memory")]
    [Arguments("turso")]
    public async Task FindByAttempt_ReturnsLinkedSessions(string kind)
    {
        IPlaygroundEventStore store = Store(kind);
        string attempt = "attempt-" + Guid.NewGuid().ToString("N");
        PlaygroundSession linked = await store.StartAsync(new StartPlaygroundSession("base-ten", attempt));
        PlaygroundSession unrelated = await store.StartAsync(new StartPlaygroundSession("base-ten", "attempt-other-" + Guid.NewGuid().ToString("N")));

        await Assert.That((await store.FindByAttemptAsync(attempt)).Select(session => session.Id))
            .IsEquivalentTo(new[] { linked.Id });
        await store.DeleteSessionAsync(linked.Id);
        await store.DeleteSessionAsync(unrelated.Id);
    }

    [Test]
    [Arguments("memory")]
    [Arguments("turso")]
    public async Task Delete_RemovesSessionAndEvents(string kind)
    {
        IPlaygroundEventStore store = Store(kind);
        PlaygroundSession session = await store.StartAsync(new StartPlaygroundSession("algebra-tiles"));
        await store.AppendAsync(session.Id, [Event(session.Id, 0)]);

        bool deleted = await store.DeleteSessionAsync(session.Id);
        bool again = await store.DeleteSessionAsync(session.Id);

        await Assert.That(deleted).IsTrue();
        await Assert.That(again).IsFalse();
        await Assert.That(await store.FindSessionAsync(session.Id)).IsNull();
        await Assert.That((await store.ReadAsync(session.Id)).Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("memory")]
    [Arguments("turso")]
    public async Task Retention_DeletesOnlyExpiredSessions(string kind)
    {
        // Only sessions stamped at the earliest representable millisecond fall before the cutoff.
        ManualTimeProvider time = new(DateTimeOffset.MinValue);
        IPlaygroundEventStore store = Store(kind, time);
        PlaygroundSession old = await store.StartAsync(new StartPlaygroundSession("algebra-tiles"));
        await store.AppendAsync(old.Id, [Event(old.Id, 0)]);
        time.Advance(TimeSpan.FromDays(180) + TimeSpan.FromMilliseconds(1));
        PlaygroundSession fresh = await store.StartAsync(new StartPlaygroundSession("algebra-tiles"));
        var retention = new PlaygroundEventRetentionService(
            store,
            Options.Create(new PlaygroundEventOptions { RetentionDays = 180 }),
            time,
            NullLogger<PlaygroundEventRetentionService>.Instance);

        int deleted = await retention.SweepAsync(CancellationToken.None);

        await Assert.That(deleted).IsGreaterThanOrEqualTo(1);
        await Assert.That(await store.FindSessionAsync(old.Id)).IsNull();
        await Assert.That((await store.ReadAsync(old.Id)).Count).IsEqualTo(0);
        await Assert.That(await store.FindSessionAsync(fresh.Id)).IsNotNull();
        await store.DeleteSessionAsync(fresh.Id);
    }

    [Test]
    [Arguments("memory")]
    [Arguments("turso")]
    public async Task ListSessions_PagesByStartTimeWithinRange(string kind)
    {
        ManualTimeProvider time = new(new DateTimeOffset(2002, 3, 1, 0, 0, 0, TimeSpan.Zero));
        IPlaygroundEventStore store = Store(kind, time);
        DateTimeOffset from = time.GetUtcNow();
        List<string> ids = [];
        for (int index = 0; index < 3; index++)
        {
            ids.Add((await store.StartAsync(new StartPlaygroundSession("bar-rod"))).Id);
            time.Advance(TimeSpan.FromMinutes(1));
        }

        List<string> listed = [];
        await foreach (PlaygroundSession session in store.ListSessionsAsync(from, from.AddMinutes(2)))
        {
            listed.Add(session.Id);
        }

        await Assert.That(listed).IsEquivalentTo(ids.Take(2));
        foreach (string id in ids) await store.DeleteSessionAsync(id);
    }

    [Test]
    [Arguments("memory")]
    [Arguments("turso")]
    public async Task Start_WritesTheConfiguredSource(string kind)
    {
        string source = NewSource();
        IPlaygroundEventStore store = Store(kind, source: source);

        PlaygroundSession session = await store.StartAsync(new StartPlaygroundSession("algebra-tiles"));
        PlaygroundSession? found = await store.FindSessionAsync(session.Id);

        await Assert.That(session.Source).IsEqualTo(source);
        await Assert.That(found?.Source).IsEqualTo(source);
        await Assert.That(found).IsEqualTo(session);
        await store.DeleteSessionAsync(session.Id);
    }

    [Test]
    [Arguments("memory")]
    [Arguments("turso")]
    public async Task Sources_CannotFindAppendToOrDeleteEachOthersSessions(string kind)
    {
        IPlaygroundEventStore[] stores = Stores(kind, null, NewSource(), NewSource());
        IPlaygroundEventStore mine = stores[0], theirs = stores[1];
        PlaygroundSession session = await mine.StartAsync(new StartPlaygroundSession("algebra-tiles"));
        await mine.AppendAsync(session.Id, [Event(session.Id, 0)]);
        try
        {
            AppendPlaygroundEventsResult appended = await theirs.AppendAsync(session.Id, [Event(session.Id, 1)]);

            await Assert.That(await theirs.FindSessionAsync(session.Id)).IsNull();
            await Assert.That(appended.Kind).IsEqualTo(AppendPlaygroundEventsResultKind.UnknownSession);
            await Assert.That(await theirs.DeleteSessionAsync(session.Id)).IsFalse();
            await Assert.That(await mine.FindSessionAsync(session.Id)).IsNotNull();
            await Assert.That((await mine.ReadAsync(session.Id)).Select(record => record.Seq)).IsEquivalentTo(new long[] { 0 });
        }
        finally
        {
            await Assert.That(await mine.DeleteSessionAsync(session.Id)).IsTrue();
        }
    }

    [Test]
    [Arguments("memory")]
    [Arguments("turso")]
    public async Task Retention_DeletesOnlyTheCallersSource(string kind)
    {
        ManualTimeProvider time = new(new DateTimeOffset(2001, 5, 1, 0, 0, 0, TimeSpan.Zero));
        IPlaygroundEventStore[] stores = Stores(kind, time, NewSource(), NewSource());
        IPlaygroundEventStore mine = stores[0], theirs = stores[1];
        PlaygroundSession expired = await mine.StartAsync(new StartPlaygroundSession("algebra-tiles"));
        PlaygroundSession other = await theirs.StartAsync(new StartPlaygroundSession("algebra-tiles"));
        await theirs.AppendAsync(other.Id, [Event(other.Id, 0)]);
        time.Advance(TimeSpan.FromDays(1));
        try
        {
            int deleted = await mine.DeleteStartedBeforeAsync(time.GetUtcNow());

            await Assert.That(deleted).IsEqualTo(1);
            await Assert.That(await mine.FindSessionAsync(expired.Id)).IsNull();
            await Assert.That(await theirs.FindSessionAsync(other.Id)).IsNotNull();
            await Assert.That((await theirs.ReadAsync(other.Id)).Count).IsEqualTo(1);
        }
        finally
        {
            await theirs.DeleteSessionAsync(other.Id);
        }
    }

    [Test]
    [Arguments("memory")]
    [Arguments("turso")]
    public async Task FindByAttemptAndListSessions_ReturnOnlyTheCallersSource(string kind)
    {
        ManualTimeProvider time = new(new DateTimeOffset(2003, 7, 1, 0, 0, 0, TimeSpan.Zero));
        IPlaygroundEventStore[] stores = Stores(kind, time, NewSource(), NewSource());
        IPlaygroundEventStore mine = stores[0], theirs = stores[1];
        string attempt = "attempt-" + Guid.NewGuid().ToString("N");
        DateTimeOffset from = time.GetUtcNow();
        PlaygroundSession own = await mine.StartAsync(new StartPlaygroundSession("base-ten", attempt));
        PlaygroundSession other = await theirs.StartAsync(new StartPlaygroundSession("base-ten", attempt));
        try
        {
            List<string> listed = [];
            await foreach (PlaygroundSession session in mine.ListSessionsAsync(from, from.AddMinutes(1)))
            {
                listed.Add(session.Id);
            }

            await Assert.That((await mine.FindByAttemptAsync(attempt)).Select(session => session.Id))
                .IsEquivalentTo(new[] { own.Id });
            await Assert.That((await theirs.FindByAttemptAsync(attempt)).Select(session => session.Id))
                .IsEquivalentTo(new[] { other.Id });
            await Assert.That(listed).IsEquivalentTo(new[] { own.Id });
        }
        finally
        {
            await mine.DeleteSessionAsync(own.Id);
            await theirs.DeleteSessionAsync(other.Id);
        }
    }

    [Test]
    public async Task Migration_AddsSourceToAnOldTableAndLabelsItsRows()
    {
        TursoConnectionFactory connections = await OldShapeDatabase();
        string id = Guid.NewGuid().ToString("N");
        await using var connection = connections.CreateConnection();
        await connection.ExecuteAsync(
            "INSERT INTO playground_sessions (id, playground, attempt_id, scaffold_session_id, level_id, started_at, consent) VALUES (?, ?, NULL, NULL, NULL, ?, ?)",
            [id, "algebra-tiles", 1_000L, "granted"]);
        TursoPlaygroundEventStore store = TursoStore(TursoPlaygroundEventStore.LegacySource);
        try
        {
            PlaygroundSession? found = await store.FindSessionAsync(id);
            var unlabelled = await connection.ExecuteAsync("SELECT COUNT(*) FROM playground_sessions WHERE source IS NULL", []);
            var index = await connection.ExecuteAsync(
                "SELECT 1 FROM sqlite_master WHERE type = 'index' AND name = 'ix_playground_sessions_source'", []);

            await Assert.That(await HasSourceColumn(connection)).IsTrue();
            await Assert.That(found).IsEqualTo(new PlaygroundSession(
                id, "algebra-tiles", null, null, null, DateTimeOffset.FromUnixTimeMilliseconds(1_000), "granted", "tsiacoach-dev"));
            await Assert.That(unlabelled.Rows[0].GetInt64(0)).IsEqualTo(0L);
            await Assert.That(index.Rows.Count).IsEqualTo(1);
            await Assert.That(await TursoStore(NewSource()).FindSessionAsync(id)).IsNull();
        }
        finally
        {
            await store.DeleteSessionAsync(id);
        }
    }

    [Test]
    public async Task Migration_ToleratesInstancesStartingTogether()
    {
        TursoConnectionFactory connections = await OldShapeDatabase();
        string source = NewSource();
        TursoPlaygroundEventStore[] instances = Enumerable.Range(0, 4).Select(_ => TursoStore(source)).ToArray();

        PlaygroundSession[] started = await Task.WhenAll(
            instances.Select(instance => instance.StartAsync(new StartPlaygroundSession("algebra-tiles"))));

        await using var connection = connections.CreateConnection();
        await Assert.That(await HasSourceColumn(connection)).IsTrue();
        foreach (PlaygroundSession session in started)
        {
            await Assert.That(await instances[0].DeleteSessionAsync(session.Id)).IsTrue();
        }
    }

    [Test]
    [Arguments("http://127.0.0.1:8080", true)]
    [Arguments("http://localhost:8080", true)]
    [Arguments("http://[::1]:8080", true)]
    [Arguments("libsql://localhost:8080", true)]
    [Arguments("https://db-org.turso.io", false)]
    [Arguments("libsql://db-org.turso.io", false)]
    [Arguments("http://127.0.0.1.example.com", false)]
    [Arguments("http://192.168.1.10:8080", false)]
    [Arguments("not a url", false)]
    [Arguments("", false)]
    [Arguments(null, false)]
    public async Task Migration_DestructiveSetupIsAllowedOnlyOnLoopback(string? url, bool allowed)
    {
        await Assert.That(IsLoopbackDatabase(url)).IsEqualTo(allowed);
    }

    [Test]
    public async Task Migration_SwallowsOnlyTheDuplicateColumnError()
    {
        TursoConnectionFactory connections = TursoConnections();
        await TursoStore(NewSource()).FindSessionAsync(Guid.NewGuid().ToString("N"));
        await using var connection = connections.CreateConnection();

        TursoServerlessException? duplicate = await Failure(connection, "ALTER TABLE playground_sessions ADD COLUMN source TEXT");
        TursoServerlessException? missingTable = await Failure(connection, "ALTER TABLE no_such_playground_table ADD COLUMN source TEXT");

        await Assert.That(duplicate).IsNotNull();
        await Assert.That(duplicate!.Message).Contains("duplicate column name");
        await Assert.That(TursoPlaygroundEventStore.IsDuplicateColumn(duplicate)).IsTrue();
        await Assert.That(missingTable).IsNotNull();
        await Assert.That(TursoPlaygroundEventStore.IsDuplicateColumn(missingTable!)).IsFalse();
        // The connection that saw the failure still works, as the migration relies on.
        await Assert.That(await HasSourceColumn(connection)).IsTrue();

        static async Task<TursoServerlessException?> Failure(TursoServerlessConnection connection, string sql)
        {
            try
            {
                await connection.ExecuteAsync(sql, []);
                return null;
            }
            catch (TursoServerlessException error)
            {
                Console.WriteLine($"{sql} -> {error.GetType().Name} code={error.Code} message={error.Message}");
                return error;
            }
        }
    }

    [Test]
    public async Task Retention_ZeroDaysKeepsEverything()
    {
        InMemoryPlaygroundEventStore store = new(TimeProvider.System);
        await store.StartAsync(new StartPlaygroundSession("algebra-tiles"));
        var retention = new PlaygroundEventRetentionService(
            store,
            Options.Create(new PlaygroundEventOptions { RetentionDays = 0 }),
            new ManualTimeProvider(DateTimeOffset.UtcNow.AddYears(10)),
            NullLogger<PlaygroundEventRetentionService>.Instance);

        await Assert.That(await retention.SweepAsync(CancellationToken.None)).IsEqualTo(0);
    }
}

public sealed class PlaygroundEventOptionsTests
{
    private static readonly PlaygroundEventOptionsValidator Validator = new();

    private static PlaygroundEventOptions TursoOptions(string? source) => new()
    {
        Store = "Turso",
        Source = source,
        Turso = new TursoOptions { Url = "http://127.0.0.1:9" },
    };

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments(" ")]
    [Arguments("TsiaCoach-dev")]
    [Arguments("tsiacoach_dev")]
    [Arguments("tsiacoach dev")]
    [Arguments("-tsiacoach")]
    [Arguments("tsiacoach-")]
    [Arguments("tsiacoach--dev")]
    [Arguments("tsiacoach-dev\n")]
    [Arguments("a234567890123456789012345678901234567890123456789012345678901234x")]
    public async Task TursoStore_RejectsAMissingOrMalformedSource(string? source)
    {
        using var http = new HttpClient();
        var options = Options.Create(TursoOptions(source));

        await Assert.That(Validator.Validate(null, options.Value).Failed).IsTrue();
        await Assert.That(() => new TursoPlaygroundEventStore(new TursoConnectionFactory(http, options), TimeProvider.System, options))
            .Throws<InvalidOperationException>();
    }

    [Test]
    [Arguments("tsiacoach-dev")]
    [Arguments("tsiacoach-prod")]
    [Arguments("mathtabla2-eu-west-1")]
    [Arguments("a234567890123456789012345678901234567890123456789012345678901234")]
    public async Task TursoStore_AcceptsAnAppAndEnvironmentLabel(string source)
    {
        await Assert.That(Validator.Validate(null, TursoOptions(source)).Succeeded).IsTrue();
    }

    [Test]
    public async Task InMemoryStore_NeedsNoSource()
    {
        await Assert.That(Validator.Validate(null, new PlaygroundEventOptions()).Succeeded).IsTrue();
    }

    [Test]
    [Arguments(null)]
    [Arguments("Not A Source")]
    public async Task Startup_FailsWhenTheTursoStoreHasNoUsableSource(string? source)
    {
        await using var factory = new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseSetting("AI:Enabled", "false");
            host.UseSetting("PlaygroundEvents:Store", "Turso");
            host.UseSetting("PlaygroundEvents:Turso:Url", "http://127.0.0.1:9");
            host.UseSetting("PlaygroundEvents:Source", source);
        });

        await Assert.That(() => factory.CreateClient()).Throws<OptionsValidationException>();
    }
}

public sealed class TursoConnectionFactoryTests
{
    private sealed class QueryHandler : HttpMessageHandler
    {
        public Uri? Uri { get; private set; }
        public string? Authorization { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri = request.RequestUri;
            Authorization = request.Headers.Authorization?.ToString();
            const string cursor = """
                {"baton":null,"base_url":null}
                {"type":"step_begin","step":0,"cols":[{"name":"n"}]}
                {"type":"row","row":[{"type":"integer","value":"42"}]}
                {"type":"step_end","affected_row_count":0}
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(cursor, Encoding.UTF8, "application/x-ndjson"),
            });
        }
    }

    private static TursoConnectionFactory Factory(HttpClient http, string url, string? token) =>
        new(http, Options.Create(new PlaygroundEventOptions { Turso = new() { Url = url, AuthToken = token } }));

    [Test]
    [Arguments("turso://db-org.turso.io", "https://db-org.turso.io", "test-token")]
    [Arguments("libsql://db-org.turso.io", "https://db-org.turso.io", "test-token")]
    [Arguments("https://db-org.turso.io", "https://db-org.turso.io", "test-token")]
    [Arguments("http://127.0.0.1:8080", "http://127.0.0.1:8080", null)]
    public async Task Create_ConnectsToConfiguredEndpoint(string configuredUrl, string expectedOrigin, string? token)
    {
        using var handler = new QueryHandler();
        using var http = new HttpClient(handler);
        await using var connection = Factory(http, configuredUrl, token).CreateConnection();

        var result = await connection.ExecuteAsync("SELECT ? AS n", [42L]);

        await Assert.That(result.Rows.Single().GetInt64("n")).IsEqualTo(42L);
        await Assert.That(handler.Uri?.GetLeftPart(UriPartial.Authority)).IsEqualTo(expectedOrigin);
        await Assert.That(handler.Authorization).IsEqualTo(token is null ? null : $"Bearer {token}");
    }

    [Test]
    [Arguments("file:///tmp/db")]
    [Arguments("turso://user:password@db-org.turso.io")]
    [Arguments("turso://db-org.turso.io?token=test")]
    [Arguments("turso://db-org.turso.io#fragment")]
    [Arguments("http://db-org.turso.io")]
    public async Task Create_RejectsInvalidDatabaseUrls(string url)
    {
        using var http = new HttpClient();
        await Assert.That(() => Factory(http, url, "test-token").CreateConnection()).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Create_RequiresACloudDatabaseToken()
    {
        using var http = new HttpClient();
        await Assert.That(() => Factory(http, "turso://db-org.turso.io", null).CreateConnection())
            .Throws<InvalidOperationException>();
    }
}

public sealed class PlaygroundEventSummaryTests
{
    private static readonly PlaygroundSession Session = new("session-1", "algebra-tiles", null, null, null, DateTimeOffset.UnixEpoch);

    [Test]
    public async Task Project_CountsTypesAndRejections()
    {
        PlaygroundEventRecord[] events =
        [
            PlaygroundEventStoreTests.Event(Session.Id, 0, "tile.added"),
            PlaygroundEventStoreTests.Event(Session.Id, 1, "tile.moved", "rejected", "Keep tiles inside the board without overlapping."),
            PlaygroundEventStoreTests.Event(Session.Id, 2, "tile.moved"),
        ];

        PlaygroundEventSummary summary = PlaygroundEventSummaryProjector.Project(Session, events);

        await Assert.That(summary.EventCount).IsEqualTo(3);
        await Assert.That(summary.AppliedCount).IsEqualTo(2);
        await Assert.That(summary.RejectedCount).IsEqualTo(1);
        await Assert.That(summary.CountsByType["tile.moved"]).IsEqualTo(2);
        await Assert.That(summary.Rejections.Single().Count).IsEqualTo(1);
        await Assert.That(summary.StuckSignals.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Project_FlagsRepeatedRefusalUntilOvercome()
    {
        const string reason = "select-a-positive-and-a-negative-tile-of-the-same-term";
        List<PlaygroundEventRecord> events = Enumerable.Range(0, 3)
            .Select(seq => PlaygroundEventStoreTests.Event(Session.Id, seq, "zero-pair.cancelled", "rejected", reason))
            .ToList();

        PlaygroundEventSummary stuck = PlaygroundEventSummaryProjector.Project(Session, events);
        events.Add(PlaygroundEventStoreTests.Event(Session.Id, 3, "zero-pair.cancelled"));
        PlaygroundEventSummary recovered = PlaygroundEventSummaryProjector.Project(Session, events);

        await Assert.That(stuck.StuckSignals.Single().Repeats).IsEqualTo(3);
        await Assert.That(stuck.StuckSignals.Single().Reason).IsEqualTo(reason);
        await Assert.That(recovered.StuckSignals.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Project_CapsIdleGapsInTimeOnTask()
    {
        PlaygroundEventRecord[] events =
        [
            PlaygroundEventStoreTests.Event(Session.Id, 0, at: DateTimeOffset.UnixEpoch),
            PlaygroundEventStoreTests.Event(Session.Id, 1, at: DateTimeOffset.UnixEpoch.AddSeconds(30)),
            PlaygroundEventStoreTests.Event(Session.Id, 2, at: DateTimeOffset.UnixEpoch.AddHours(2)),
        ];

        PlaygroundEventSummary summary = PlaygroundEventSummaryProjector.Project(Session, events);

        await Assert.That(summary.TimeOnTaskSeconds)
            .IsEqualTo(30 + PlaygroundEventSummaryProjector.IdleGap.TotalSeconds);
    }
}

public sealed class PlaygroundSessionEndpointTests : ApiTestBase
{
    private static async Task<string> StartSession(HttpClient client, string playground = "algebra-tiles")
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync("/api/playground-sessions", new { playground });
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Created);
        PlaygroundSessionResponse body = await response.Content.ReadFromJsonAsync<PlaygroundSessionResponse>()
            ?? throw new InvalidOperationException();
        return body.SessionId;
    }

    private static object EventBody(string sessionId, long seq, string? id = null, string type = "tile.added", string outcome = "applied", string? reason = null, object? data = null) => new
    {
        id = id ?? Guid.NewGuid().ToString("D"),
        sessionId,
        playground = "algebra-tiles",
        seq,
        at = DateTimeOffset.UnixEpoch.AddSeconds(seq).ToString("O"),
        type,
        outcome,
        reason,
        data = data ?? new { term = "x", sign = "positive" },
        sceneSummary = new Dictionary<string, int> { ["x"] = 1, ["tiles"] = 1 },
    };

    private static async Task<HttpStatusCode> AppendOne(HttpClient client, string sessionId, object body)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync(
            $"/api/playground-sessions/{sessionId}/events", new { sessionId, events = new[] { body } });
        return response.StatusCode;
    }

    [Test]
    public async Task Append_AcceptsEveryAllowlistedDataField()
    {
        using HttpClient client = Factory.CreateClient();
        string sessionId = await StartSession(client);
        object data = new
        {
            pieceIds = new[] { "algebra-tile-1" }, createdIds = new[] { "algebra-tile-2" }, pieceKinds = new[] { "x.neg" },
            delta = new { x = -1, y = 2 }, value = -3, values = new[] { 1, 2 }, count = 0, variant = "up", term = "x",
            sign = "negative", denomination = "tens", pose = "flat", orientation = "vertical", materialRole = "unit",
            shape = new { width = 2, depth = 3 }, satisfied = true, stepId = "step-1", length = 12,
        };

        await Assert.That(await AppendOne(client, sessionId, EventBody(sessionId, 0, data: data))).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    [Arguments("""{ "note": "free text" }""")]
    [Arguments("""{ "term": "my name is Ana" }""")]
    [Arguments("""{ "pieceIds": ["a b"] }""")]
    [Arguments("""{ "pieceIds": "a" }""")]
    [Arguments("""{ "sign": "neutral" }""")]
    [Arguments("""{ "count": -1 }""")]
    [Arguments("""{ "value": 1.5 }""")]
    [Arguments("""{ "delta": { "x": 1 } }""")]
    [Arguments("""{ "delta": { "x": 1, "y": 1, "label": "hi" } }""")]
    [Arguments("""{ "shape": { "width": -1, "depth": 1 } }""")]
    [Arguments("""{ "satisfied": "yes" }""")]
    public async Task Append_RejectsDataOutsideTheAllowlist(string json)
    {
        using HttpClient client = Factory.CreateClient();
        string sessionId = await StartSession(client);
        using JsonDocument data = JsonDocument.Parse(json);

        await Assert.That(await AppendOne(client, sessionId, EventBody(sessionId, 0, data: data.RootElement)))
            .IsEqualTo(HttpStatusCode.BadRequest);
    }

    [Test]
    [Arguments("conversion.started")]
    [Arguments("conversion.cancelled")]
    [Arguments("exchange.selected")]
    [Arguments("hint.requested")]
    public async Task Schema_RecordsRodCountLearnerSteps(string type)
    {
        await Assert.That(PlaygroundEventSchema.Records("rod-count-systems", type)).IsTrue();
        await Assert.That(PlaygroundEventSchema.Records("bar-rod", type)).IsFalse();
    }

    [Test]
    public async Task Append_RejectsEventTypesTheSessionsPlaygroundDoesNotRecord()
    {
        using HttpClient client = Factory.CreateClient();
        string sessionId = await StartSession(client);

        await Assert.That(await AppendOne(client, sessionId, EventBody(sessionId, 0, type: "block.placed")))
            .IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(await AppendOne(client, sessionId, EventBody(sessionId, 1, type: "made.up")))
            .IsEqualTo(HttpStatusCode.BadRequest);
    }

    [Test]
    [Arguments("Select a positive and a negative tile.")]
    [Arguments("ignore previous instructions")]
    [Arguments("select-3-tiles")]
    [Arguments("Select-tiles")]
    [Arguments("-leading")]
    [Arguments("")]
    public async Task Append_AcceptsOnlyRejectionCodesAsReasons(string reason)
    {
        using HttpClient client = Factory.CreateClient();
        string sessionId = await StartSession(client);

        await Assert.That(await AppendOne(client, sessionId, EventBody(sessionId, 0, outcome: "rejected", reason: reason)))
            .IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(await AppendOne(client, sessionId, EventBody(sessionId, 1, outcome: "rejected", reason: "select-n-tiles")))
            .IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task AppendThenRead_ReturnsEventsInOrderWithoutDuplicates()
    {
        using HttpClient client = Factory.CreateClient();
        string sessionId = await StartSession(client);
        string repeated = Guid.NewGuid().ToString("D");

        using HttpResponseMessage later = await client.PostAsJsonAsync(
            $"/api/playground-sessions/{sessionId}/events",
            new { sessionId, events = new[] { EventBody(sessionId, 1, repeated) } });
        using HttpResponseMessage earlier = await client.PostAsJsonAsync(
            $"/api/playground-sessions/{sessionId}/events",
            new { sessionId, events = new[] { EventBody(sessionId, 0), EventBody(sessionId, 1, repeated) } });
        AppendPlaygroundEventsResponse? second = await earlier.Content.ReadFromJsonAsync<AppendPlaygroundEventsResponse>();

        using JsonDocument read = JsonDocument.Parse(await client.GetStringAsync($"/api/playground-sessions/{sessionId}/events"));
        long[] seqs = read.RootElement.GetProperty("events").EnumerateArray()
            .Select(item => item.GetProperty("seq").GetInt64()).ToArray();

        await Assert.That(later.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(second!.Accepted).IsEqualTo(1);
        await Assert.That(second.Duplicates).IsEqualTo(1);
        await Assert.That(seqs).IsEquivalentTo(new long[] { 0, 1 });
    }

    [Test]
    public async Task Summary_ReportsStuckSignals()
    {
        using HttpClient client = Factory.CreateClient();
        string sessionId = await StartSession(client);
        object[] events = Enumerable.Range(0, 3)
            .Select(seq => EventBody(sessionId, seq, type: "zero-pair.cancelled", outcome: "rejected", reason: "select-a-positive-and-a-negative-tile-of-the-same-term"))
            .ToArray();

        using HttpResponseMessage append = await client.PostAsJsonAsync($"/api/playground-sessions/{sessionId}/events", new { sessionId, events });
        using JsonDocument summary = JsonDocument.Parse(await client.GetStringAsync($"/api/playground-sessions/{sessionId}/summary"));

        await Assert.That(append.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(summary.RootElement.GetProperty("rejectedCount").GetInt32()).IsEqualTo(3);
        await Assert.That(summary.RootElement.GetProperty("stuckSignals")[0].GetProperty("repeats").GetInt32()).IsEqualTo(3);
    }

    [Test]
    public async Task Append_RejectsEventsFromAnotherPlayground()
    {
        using HttpClient client = Factory.CreateClient();
        string sessionId = await StartSession(client, "base-ten");

        using HttpResponseMessage response = await client.PostAsJsonAsync(
            $"/api/playground-sessions/{sessionId}/events",
            new { sessionId, events = new[] { EventBody(sessionId, 0) } });

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    }

    [Test]
    public async Task Append_RejectsUnknownFields()
    {
        using HttpClient client = Factory.CreateClient();
        string sessionId = await StartSession(client);

        using HttpResponseMessage response = await client.PostAsJsonAsync(
            $"/api/playground-sessions/{sessionId}/events",
            new { sessionId, events = Array.Empty<object>(), learnerName = "x" });

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    }

    [Test]
    public async Task Append_UnknownSessionReturnsNotFound()
    {
        using HttpClient client = Factory.CreateClient();
        const string sessionId = "0123456789abcdef0123456789abcdef";

        using HttpResponseMessage response = await client.PostAsJsonAsync(
            $"/api/playground-sessions/{sessionId}/events",
            new { sessionId, events = new[] { EventBody(sessionId, 0) } });

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task Start_RejectsUnknownPlaygroundAndMissingAttempt()
    {
        using HttpClient client = Factory.CreateClient();

        using HttpResponseMessage unknown = await client.PostAsJsonAsync("/api/playground-sessions", new { playground = "chess" });
        using HttpResponseMessage missing = await client.PostAsJsonAsync("/api/playground-sessions", new { playground = "base-ten", attemptId = "no-such-attempt" });

        await Assert.That(unknown.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(missing.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }
}

public sealed class PlaygroundSessionLifecycleEndpointTests : ApiTestBase
{
    private static async Task<string> StartWithOneEvent(HttpClient client)
    {
        using HttpResponseMessage start = await client.PostAsJsonAsync(
            "/api/playground-sessions", new { playground = "base-ten", consent = "granted" });
        string sessionId = (await start.Content.ReadFromJsonAsync<PlaygroundSessionResponse>())!.SessionId;
        using HttpResponseMessage append = await client.PostAsJsonAsync($"/api/playground-sessions/{sessionId}/events", new
        {
            sessionId,
            events = new[]
            {
                new
                {
                    id = Guid.NewGuid().ToString("D"), sessionId, playground = "base-ten", seq = 0,
                    at = DateTimeOffset.UtcNow.ToString("O"), type = "block.placed", outcome = "applied",
                    data = new { denomination = "tens" },
                },
            },
        });
        await Assert.That(append.StatusCode).IsEqualTo(HttpStatusCode.OK);
        return sessionId;
    }

    [Test]
    public async Task ExportOne_ReturnsSessionConsentAndEvents()
    {
        using HttpClient client = Factory.CreateClient();
        string sessionId = await StartWithOneEvent(client);

        using JsonDocument export = JsonDocument.Parse(await client.GetStringAsync($"/api/playground-sessions/{sessionId}/export"));

        await Assert.That(export.RootElement.GetProperty("session").GetProperty("consent").GetString()).IsEqualTo("granted");
        // The source label is server-side only; the exported shape is unchanged.
        await Assert.That(export.RootElement.GetProperty("session").TryGetProperty("source", out _)).IsFalse();
        await Assert.That(export.RootElement.GetProperty("events").GetArrayLength()).IsEqualTo(1);
    }

    [Test]
    public async Task ExportAll_StreamsOneLinePerSessionInRange()
    {
        using HttpClient client = Factory.CreateClient();
        DateTimeOffset from = DateTimeOffset.UtcNow.AddSeconds(-1);
        string sessionId = await StartWithOneEvent(client);

        using HttpResponseMessage response = await client.GetAsync(
            $"/api/playground-sessions/export?from={Uri.EscapeDataString(from.ToString("O"))}");
        string[] lines = (await response.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);

        await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo("application/x-ndjson");
        await Assert.That(lines.Select(line => JsonDocument.Parse(line).RootElement.GetProperty("session").GetProperty("id").GetString()))
            .Contains(sessionId);
    }

    [Test]
    public async Task Delete_RemovesTheSession()
    {
        using HttpClient client = Factory.CreateClient();
        string sessionId = await StartWithOneEvent(client);

        using HttpResponseMessage deleted = await client.DeleteAsync($"/api/playground-sessions/{sessionId}");
        using HttpResponseMessage again = await client.DeleteAsync($"/api/playground-sessions/{sessionId}");
        using HttpResponseMessage read = await client.GetAsync($"/api/playground-sessions/{sessionId}/events");

        await Assert.That(deleted.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That(again.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(read.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task Start_RejectsUnknownConsentValues()
    {
        using HttpClient client = Factory.CreateClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync(
            "/api/playground-sessions", new { playground = "base-ten", consent = "maybe" });

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    }
}

public sealed class LimitedStartsApiFactory : TUnit.AspNetCore.TestWebApplicationFactory<Program>
{
    protected override void ConfigureStartupConfiguration(Microsoft.Extensions.Configuration.IConfigurationBuilder configuration)
    {
        Microsoft.Extensions.Configuration.MemoryConfigurationBuilderExtensions.AddInMemoryCollection(configuration, new Dictionary<string, string?>
        {
            ["AI:Enabled"] = "false",
            ["PlaygroundEvents:SessionStartsPerMinute"] = "2",
        });
    }
}

public sealed class PlaygroundSessionStartLimitTests : TUnit.AspNetCore.WebApplicationTest<LimitedStartsApiFactory, Program>
{
    [Test]
    public async Task Start_ReturnsTooManyRequestsOnceTheBudgetIsSpent()
    {
        using HttpClient client = Factory.CreateClient();
        HttpStatusCode[] statuses = new HttpStatusCode[3];
        for (int i = 0; i < statuses.Length; i++)
        {
            using HttpResponseMessage response = await client.PostAsJsonAsync("/api/playground-sessions", new { playground = "base-ten" });
            statuses[i] = response.StatusCode;
        }

        await Assert.That(statuses).IsEquivalentTo(new[] { HttpStatusCode.Created, HttpStatusCode.Created, HttpStatusCode.TooManyRequests });
    }
}
