using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using WinBackground;
using static OrgDirectory.Tests.Users;

namespace OrgDirectory.Tests;

/// <summary>No test depends on when the machine running it woke: scheduled syncs see no wake unless a test gives one.</summary>
internal static class NoWakeForTests
{
    [ModuleInitializer]
    internal static void Init() => Sync.SettleSource = new Settling(new FakeWakes(null), cacheFor: TimeSpan.Zero);
}

/// <summary>Wakes and the logon as a test says.</summary>
public sealed class FakeWakes(DateTime? wakeUtc) : IWakeSource
{
    public DateTime? LastWakeUtc() => wakeUtc;

    public DateTime? LogonUtc() => null;
}

/// <summary>Graph that needs a sign-in for its first few reads, as Microsoft's single sign-on just after a wake (or
/// fails them with the error given: Graph throttling, say).</summary>
internal sealed class NotReadyGraph(IGraph inner, int failures, Func<string, Exception>? error = null) : IGraph
{
    public int Reads { get; private set; }

    public IEnumerable<JsonNode?> Pages(string url, IReadOnlyList<string> scopes)
    {
        if (++Reads <= failures)
            throw error?.Invoke(url) ?? new M365Graph.SignInNeededException("No cached sign-in. At a console, run: org-directory sign-in");
        return inner.Pages(url, scopes);
    }

    public void Token()
    {
    }
}

/// <summary>1.5.0: a scheduled sync just after a wake retries quietly and notifies only a failure that lasts (the 2 Dec
/// 2026 19:57 sync found the Edge profile still open from another tool's run).</summary>
public sealed class SettleTests : IDisposable
{
    private const string Settings = """
        state_file = "state.json"
        log_file = "log.txt"
        [[chart]]
        name = "tech"
        root = "cto@example.com"
        output = "org/tech.md"
        heading = "Technology"
        """;

    private static readonly DateTime Wake = new(2026, 12, 2, 19, 57, 0, DateTimeKind.Utc);
    private readonly TempFolder dir = new();
    private readonly List<string> notes = [];

    public SettleTests() => dir.Write("config.toml", Settings);

    public void Dispose() => dir.Dispose();

    private int Sync(IGraph graph, DateTime wake)
    {
        var utc = Wake.AddSeconds(40);
        return Cli.Run(["--config", dir.File("config.toml"), "sync", "--scheduled"], new CliHost
        {
            Out = TextWriter.Null,
            Err = TextWriter.Null,
            Graph = (_, _) => graph,
            Notify = (title, lines) => notes.Add(title + ": " + string.Join(" / ", lines)),
            Settle = new SettleOptions
            {
                Window = TimeSpan.FromMinutes(5),
                Settling = new Settling(new FakeWakes(wake), () => utc, TimeSpan.Zero),
                Delay = (wait, _) =>
                {
                    utc += wait;
                    return Task.CompletedTask;
                },
            },
        });
    }

    private string Log => File.ReadAllText(dir.File("log.txt"));

    [Fact]
    public void A_sign_in_failure_just_after_waking_is_held_and_the_retry_works()
    {
        var graph = new NotReadyGraph(new FakeGraph(Org()), failures: 2);
        Assert.Equal(0, Sync(graph, Wake));
        Assert.Equal(3, graph.Reads);
        Assert.Empty(notes);
        Assert.Contains("settle: held, not notified: sync failed 40 s after waking", Log, StringComparison.Ordinal);
        Assert.Contains("settle: sync worked on try 3", Log, StringComparison.Ordinal);
    }

    [Fact]
    public void Graph_throttling_just_after_waking_is_held_and_the_retry_works()
    {
        // 1.5.2: every tool runs at once on a wake and Graph throttles the burst (3 Dec 2026).
        var graph = new NotReadyGraph(new FakeGraph(Org()), failures: 2, url => new M365Graph.GraphRequestException(
            System.Net.HttpStatusCode.TooManyRequests, "GET", url, "{\"error\":{\"code\":\"ApplicationThrottled\"}}"));
        Assert.Equal(0, Sync(graph, Wake));
        Assert.Equal(3, graph.Reads);
        Assert.Empty(notes);
        Assert.Contains("settle: held, not notified: sync failed 40 s after waking (throttled: GraphRequestException: Graph 429", Log, StringComparison.Ordinal);
        Assert.Contains("settle: sync worked on try 3", Log, StringComparison.Ordinal);
        Assert.DoesNotContain("sync failed:", Log, StringComparison.Ordinal);
    }

    [Fact]
    public void A_failure_that_lasts_past_the_window_notifies_once_with_the_note()
    {
        var graph = new NotReadyGraph(new FakeGraph(Org()), failures: int.MaxValue);
        Assert.Equal(2, Sync(graph, Wake));
        Assert.True(graph.Reads > 2);
        var note = Assert.Single(notes);
        Assert.StartsWith("org-directory needs a sign-in: ", note, StringComparison.Ordinal);
        Assert.EndsWith(" (also failing since " + Wake.AddSeconds(40).ToLocalTime().ToString("HH:mm") + ", just after waking)", note, StringComparison.Ordinal);
    }

    [Fact]
    public void Outside_the_window_it_notifies_at_once()
    {
        var graph = new NotReadyGraph(new FakeGraph(Org()), failures: int.MaxValue);
        Assert.Equal(2, Sync(graph, Wake.AddMinutes(-20)));
        Assert.Equal(1, graph.Reads);
        Assert.DoesNotContain("also failing", Assert.Single(notes), StringComparison.Ordinal);
    }

    [Fact]
    public void Settle_minutes_is_a_known_setting() => Assert.Contains("settle_minutes", Config.KnownKeys);
}
