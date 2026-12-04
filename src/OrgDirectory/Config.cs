using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using PyCompat;
using Tomlyn;
using Tomlyn.Model;
using WinBackground;

namespace OrgDirectory;

/// <summary>One [[chart]]: someone, and everyone under them.</summary>
public sealed record Chart(string Name, string Root, string Output, string Heading = "", int Depth = 0, int ChangesDepth = 0);

/// <summary>The settings file: who signs in, and which org charts to write.
///
///     base = "base-config.toml"               # optional: settings shared with other tools
///     login_hint = "you@example.com"          # optional
///     tenant = "organizations"                # optional: a tenant id pins sign-in to one organisation
///     msal_cache = "..."                      # optional: share another tool's sign-in
///     state_file = "..."                      # optional: the last snapshot of the directory
///     log_file = "..."                        # optional
///     after_run = ["python", "commit.py"]     # optional: run after a sync that wrote files (JSON on stdin)
///     changes_file = "org/changes.md"         # optional: a running log of what changed, newest first
///
///     [schedule]                              # optional: when autostart's sync runs (background-tools-lib's shared keys)
///     daily_at = "09:00"                      # daily at this time (the default), and at logon
///     # daily_at at the top level is the old name: still read, with a line in the log
///
///     [git]                                   # optional: commit what a sync wrote (see the README)
///     repo = "."
///     push = true
///     trailers = ["Co-Authored-By: Name &lt;name@example.com&gt;"]
///
///     [review]                                # optional: what changed, as an item in a review queue
///     file = "%LOCALAPPDATA%/my-tools/review.json"
///     source = "org-directory"
///
///     [[chart]]
///     name = "technology"
///     root = "head.of.tech@example.com"       # the person at the top, by email or sign-in name
///     output = "org/technology.md"            # relative to this file
///     heading = "Technology"                  # optional: the file's title
///     depth = 0                               # optional: levels below the top to include (0: all)
///     changes_depth = 0                       # optional: report changes only this far down (0: all)
///
///     [contacts]                              # optional: emergency contact sheets, with phone numbers
///     folder = "~/OneDrive/Emergency contacts"   # NOT a repo: they hold personal numbers
///
///     [[contacts.group]]
///     name = "My team"
///     root = "you@example.com"                # someone and everyone under them...
///     depth = 1                               # ...this many levels down (0: all)
///     people = ["peer@example.com"]           # ...and/or a list, by email
///
///     [people_first]                          # optional: add the numbers People First lets you see
///     enabled = true                          # the switch: false (or no section) uses the directory alone
///     url = "https://yourorg.people-first.com"
///     tenant_code = "yourorg"                 # optional: default, the first part of url
///     account = "you@example.com"             # optional: the account to pick at sign-in (default login_hint)
///     edge_profile = "..."                    # optional: its own Edge profile (default under LOCALAPPDATA)
///
/// Paths may use ~ and %VARIABLES%; relative paths are relative to the settings file. The same file the Python version
/// read, read the same way: paths come out as the same text, so the state, log, locks and hook are shared.</summary>
public sealed partial class Config
{
    public const string EnvConfig = "ORG_DIRECTORY_CONFIG";

    public const string Template = """
        # org-directory settings. See the README.
        # base = "base-config.toml"
        # login_hint = "you@example.com"
        # changes_file = "org/changes.md"

        # One [[chart]] per org chart: someone, and everyone under them.
        # [[chart]]
        # name = "my-department"
        # root = "head.of.department@example.com"
        # output = "org/my-department.md"

        """;

    public required string Path { get; init; }
    public List<Chart> Charts { get; } = [];
    public string? LoginHint { get; init; }
    public string Tenant { get; init; } = "organizations";
    public string? MsalCache { get; init; }
    public required string StateFile { get; init; }
    public required string LogFile { get; init; }
    public List<string> AfterRun { get; init; } = [];

    /// <summary>[git], or null: nothing committed. Commits what a sync wrote (with --hook).</summary>
    public RepoCommit.GitSettings? Git { get; init; }

    /// <summary>[review], or null: nothing queued. One item for a sync's changes.</summary>
    public ReviewQueue.ReviewSettings? Review { get; init; }
    public string DailyAt { get; init; } = "09:00";

    /// <summary>The tool's own defaults for [schedule]: the sync daily at 09:00 and at logon.</summary>
    public static readonly ScheduleSettings ScheduleDefaults = new() { DailyAt = "09:00" };

    /// <summary>[schedule] (a job): when autostart's sync runs. daily_at at the top level is its old name.</summary>
    public ScheduleSettings Schedule { get; init; } = ScheduleDefaults;

    /// <summary>Old setting names still read: one log line each when a scheduled sync runs.</summary>
    public IReadOnlyList<string> Deprecations { get; init; } = [];
    public string? ChangesFile { get; init; }
    public ContactSettings? Contacts { get; set; }
    public PeopleFirstSettings PeopleFirst { get; set; } = new();

    public static string? Environment(string name) =>
        string.IsNullOrEmpty(name) || name.Contains('\0') ? null : System.Environment.GetEnvironmentVariable(name);

    /// <summary>%APPDATA%\org-directory\config.toml (or under the home folder if APPDATA isn't set).</summary>
    public static string DefaultPath(Func<string, string?>? env = null)
    {
        env ??= Environment;
        var appData = env("APPDATA");
        return PyPath.Pure(System.IO.Path.Combine(string.IsNullOrEmpty(appData) ? PyPath.Home(env) : appData, "org-directory", "config.toml"));
    }

    /// <summary>%LOCALAPPDATA%\org-directory: the default state, log and Edge profile.</summary>
    public static string LocalFolder(Func<string, string?>? env = null)
    {
        env ??= Environment;
        var local = env("LOCALAPPDATA");
        return PyPath.Pure(System.IO.Path.Combine(string.IsNullOrEmpty(local) ? PyPath.Home(env) : local, "org-directory"));
    }

    private static string PathSetting(string value, string folder, Func<string, string?> env)
    {
        var expanded = PyPath.Pure(PyPath.ExpandVars(PyPath.ExpandUser(value, env), env));
        return PyPath.IsAbsolute(expanded) ? expanded : PyPath.Resolve(System.IO.Path.Combine(folder, expanded));
    }

    /// <summary>12 hex characters from the settings path, ignoring case: the default state file's name.</summary>
    internal static string StateKey(string path) =>
        System.Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Py.Lower(path))))[..12];

    [GeneratedRegex(@"\A([01][0-9]|2[0-3]):[0-5][0-9]\z", RegexOptions.CultureInvariant)]
    private static partial Regex DailyAtPattern();

    /// <summary>Every top-level setting this tool reads: what a base file (base = "...") may supply.</summary>
    public static readonly string[] KnownKeys =
    [
        "login_hint", "tenant", "msal_cache", "state_file", "log_file", "after_run", "daily_at", "changes_file", "git",
        "review", "chart", "contacts", "people_first", "schedule", Settling.SettingName,
    ];

    /// <summary>load(path): the given path, else ORG_DIRECTORY_CONFIG, else the default. Throws FileNotFoundException if
    /// there's no file there, and PyValueError for settings that can't be used.</summary>
    public static Config Load(string? path = null, Func<string, string?>? env = null)
    {
        env ??= Environment;
        var given = !string.IsNullOrEmpty(path) ? path : env(EnvConfig) is { Length: > 0 } fromEnv ? fromEnv : DefaultPath(env);
        var full = PyPath.Resolve(given);
        if (!File.Exists(full))
            throw new FileNotFoundException($"No settings file at {full}. Run `org-directory config` to create one.");
        TomlTable raw;
        try
        {
            var text = PyStr.ReadText(full);
            if (text.StartsWith('﻿'))
                throw new PyValueError("Invalid statement (at line 1, column 1)");   // tomllib refuses a byte order mark
            var read = BaseSettings.Read(text, full, env, KnownKeys);
            Settling.Configure(read.Raw, full);   // settle_minutes (1.5.0): the window after a wake or logon
            raw = read.Raw;
            env = read.Env;   // from here on, paths expand with the base's [paths] first
        }
        catch (FormatException error)   // the base it names: missing, unreadable, or not a base
        {
            throw new PyValueError(error.Message, error);
        }
        catch (Exception error) when (error is not (IOException or UnauthorizedAccessException or PyValueError))
        {
            throw new PyValueError($"{full}: {error.Message}");
        }
        var folder = System.IO.Path.GetDirectoryName(full)!;
        var local = LocalFolder(env);
        string? Text(string key) => raw.TryGetValue(key, out var value) ? Str(value, key) : null;
        string? OptionalPath(string key) => Truthy(raw, key) ? PathSetting(Str(raw[key], key), folder, env) : null;

        // [schedule], the shared scheduling settings; daily_at at the top level is its old name, still read (not both).
        var oldDaily = Text("daily_at");
        // Python's \d matches any Unicode digit; the times Task Scheduler takes are ASCII, and so is this check.
        if (oldDaily is not null && !DailyAtPattern().IsMatch(oldDaily))
            throw new PyValueError($"daily_at in {full} should be a time such as \"09:00\".");
        var deprecations = new List<string>();
        ScheduleSettings schedule;
        if (raw.TryGetValue("schedule", out var section))
        {
            if (oldDaily is not null)
                throw new PyValueError($"{full}: daily_at and [schedule] are both set: keep daily_at under [schedule].");
            if (section is not TomlTable scheduleTable)
                throw new PyValueError($"{full}: schedule should be a [schedule] table.");
            try
            {
                schedule = ScheduleSettings.Parse(scheduleTable, ScheduleDefaults, TaskKind.Job, $"{full}: [schedule]");
            }
            catch (FormatException error)
            {
                throw new PyValueError(error.Message);
            }
        }
        else if (oldDaily is not null)
        {
            schedule = ScheduleDefaults with { DailyAt = oldDaily };
            deprecations.Add("daily_at at the top level is the old name: move it to [schedule] daily_at");
        }
        else
            schedule = ScheduleDefaults;
        var dailyAt = schedule.DailyAt ?? "09:00";
        RepoCommit.GitSettings? git = null;
        ReviewQueue.ReviewSettings? review = null;
        try
        {
            if (raw.TryGetValue("git", out var gitSection))
                git = RepoCommit.GitSettings.Read(gitSection, full, value => PathSetting(value, folder, env));
            if (raw.TryGetValue("review", out var reviewSection))
                review = ReviewQueue.ReviewSettings.Read(reviewSection, full, value => PathSetting(value, folder, env));
        }
        catch (FormatException error)
        {
            throw new PyValueError(error.Message);
        }
        if (git is not null && !Directory.Exists(git.Repo))
            throw new PyValueError($"repo under [git] in {full} isn't a folder: {git.Repo}");
        var config = new Config
        {
            Path = full,
            Git = git,
            Review = review,
            LoginHint = Text("login_hint"),
            Tenant = Text("tenant") ?? "organizations",
            MsalCache = OptionalPath("msal_cache"),
            StateFile = OptionalPath("state_file") ?? PyPath.Pure(System.IO.Path.Combine(local, $"state-{StateKey(full)}.json")),
            LogFile = OptionalPath("log_file") ?? PyPath.Pure(System.IO.Path.Combine(local, "org-directory.log")),
            AfterRun = raw.TryGetValue("after_run", out var hook) ? Strings(hook, "after_run") : [],
            DailyAt = dailyAt,
            Schedule = schedule,
            Deprecations = deprecations,
            ChangesFile = OptionalPath("changes_file"),
        };

        var names = new HashSet<string>();
        var i = 0;
        foreach (var item in Tables(raw, "chart", full))
        {
            i++;
            var name = item.TryGetValue("name", out var named) ? Str(named, "name") : $"chart{i}";
            var missing = new[] { "root", "output" }.Where(key => !Truthy(item, key)).ToList();
            if (missing.Count > 0)
                throw new PyValueError($"[[chart]] {name} in {full} has no {string.Join(", ", missing)}.");
            if (!names.Add(name))
                throw new PyValueError($"Two charts in {full} are called {name}.");
            config.Charts.Add(new Chart(name, Str(item["root"], "root"), PathSetting(Str(item["output"], "output"), folder, env),
                item.TryGetValue("heading", out var heading) ? Str(heading, "heading") : "",
                item.TryGetValue("depth", out var depth) ? Int(depth, "depth") : 0,
                item.TryGetValue("changes_depth", out var changesDepth) ? Int(changesDepth, "changes_depth") : 0));
        }
        config.Contacts = ContactsSection(raw.TryGetValue("contacts", out var contacts) ? contacts : null, full, folder, env);
        config.PeopleFirst = PeopleFirstSection(raw.TryGetValue("people_first", out var peopleFirst) ? peopleFirst : null, config, local, env);
        return config;
    }

    private static ContactSettings? ContactsSection(object? value, string path, string folder, Func<string, string?> env)
    {
        if (value is not TomlTable raw || raw.Count == 0)
        {
            if (value is null || value is TomlTable)
                return null;
            throw new PyValueError($"{path}: contacts must be a [contacts] table.");
        }
        if (!Truthy(raw, "folder"))
            throw new PyValueError($"[contacts] in {path} has no folder.");
        var groups = new List<ContactGroup>();
        var i = 0;
        foreach (var item in Tables(raw, "group", path))
        {
            i++;
            var name = item.TryGetValue("name", out var named) ? Str(named, "name") : $"Group {i}";
            if (!Truthy(item, "root") && !Truthy(item, "people"))
                throw new PyValueError($"[[contacts.group]] {name} in {path} needs a root, people, or both.");
            groups.Add(new ContactGroup(name,
                item.TryGetValue("root", out var root) ? Str(root, "root") : "",
                item.TryGetValue("depth", out var depth) ? Int(depth, "depth") : 0,
                item.TryGetValue("people", out var people) ? Strings(people, "people") : []));
        }
        if (groups.Count == 0)
            throw new PyValueError($"[contacts] in {path} has no [[contacts.group]].");
        var setting = Str(raw["folder"], "folder");
        var resolved = PathSetting(setting, folder, env);
        return new ContactSettings(resolved, groups, ContactsSkipped(setting, resolved, env));
    }

    [GeneratedRegex(@"%([A-Za-z_][A-Za-z0-9_()]*)%", RegexOptions.CultureInvariant)]
    private static partial Regex WindowsVariable();

    /// <summary>Why the contact sheets can't be written to this folder, or null. They hold personal numbers, so they
    /// must never land in a git repo or an assistant's folder (which may be one, and syncs): an unset variable is left
    /// as text and the path then resolves against the settings file's folder, so "%OneDriveCommercial%/Emergency
    /// contacts" on a machine without OneDrive for work would put them in config/. Refused rather than failed, so the
    /// charts carry on.</summary>
    internal static string? ContactsSkipped(string value, string resolved, Func<string, string?> env)
    {
        var expanded = PyPath.ExpandVars(PyPath.ExpandUser(value, env), env);
        var unset = WindowsVariable().Matches(expanded).Select(m => m.Groups[1].Value)
            .Where(name => string.IsNullOrEmpty(env(name))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (unset.Count > 0)
            return $"[contacts] folder names {string.Join(", ", unset.Select(n => $"%{n}%"))}, which isn't set on this machine"
                   + (unset.Any(n => n.StartsWith("OneDrive", StringComparison.OrdinalIgnoreCase)) ? " (OneDrive for work not signed in?)" : "")
                   + "; the sheets are written once it is";
        try
        {
            for (var dir = new DirectoryInfo(resolved); dir is not null; dir = dir.Parent)
            {
                if (Directory.Exists(System.IO.Path.Combine(dir.FullName, ".git")) || File.Exists(System.IO.Path.Combine(dir.FullName, ".git")))
                    return $"[contacts] folder {resolved} is inside a git repo ({dir.FullName}): the sheets hold personal numbers, so they're never written there";
                if (File.Exists(System.IO.Path.Combine(dir.FullName, "config", "right-hand.toml")))
                    return $"[contacts] folder {resolved} is inside an assistant's folder ({dir.FullName}): the sheets hold personal numbers, so they're never written there";
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
        }
        return null;
    }

    private static PeopleFirstSettings PeopleFirstSection(object? value, Config config, string local, Func<string, string?> env)
    {
        if (value is not TomlTable raw || !Truthy(raw, "enabled"))
            return new PeopleFirstSettings(Enabled: false);
        var url = (raw.TryGetValue("url", out var u) ? Str(u, "url") : "").TrimEnd('/');
        if (!url.StartsWith("https://", StringComparison.Ordinal))
            throw new PyValueError($"[people_first] in {config.Path} needs url, such as \"https://yourorg.people-first.com\".");
        var tenant = Truthy(raw, "tenant_code") ? Str(raw["tenant_code"], "tenant_code") : PeopleFirstClient.Settings.DefaultTenantCode(url);
        if (tenant.Length == 0)
            throw new PyValueError($"[people_first] in {config.Path} needs tenant_code: it couldn't be worked out from the url.");
        var account = Truthy(raw, "account") ? Str(raw["account"], "account") : !string.IsNullOrEmpty(config.LoginHint) ? config.LoginHint : "";
        return new PeopleFirstSettings(true, url, tenant, account,
            Truthy(raw, "edge_profile") ? PathSetting(Str(raw["edge_profile"], "edge_profile"), System.IO.Path.GetDirectoryName(config.Path)!, env)
                                        : PyPath.Pure(System.IO.Path.Combine(local, "edge-profile")));
    }

    /// <summary>create_default(): the default settings file, from the template if it isn't there yet.</summary>
    public static string CreateDefault(Func<string, string?>? env = null)
    {
        var path = DefaultPath(env);
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            PyStr.WriteText(path, Template.ReplaceLineEndings("\n"));
        }
        return path;
    }

    private static IEnumerable<TomlTable> Tables(TomlTable raw, string key, string path)
    {
        if (!raw.TryGetValue(key, out var value))
            return [];
        return value switch
        {
            TomlTableArray tables => tables,
            TomlArray { Count: 0 } => [],
            _ => throw new PyValueError($"{path}: {key} must be a list of [[{key}]] tables."),
        };
    }

    /// <summary>Python's truthiness of a setting that's there (bool(raw.get(key))).</summary>
    private static bool Truthy(TomlTable table, string key) =>
        table.TryGetValue(key, out var value) && value switch
        {
            null => false,
            string s => s.Length > 0,
            bool b => b,
            long l => l != 0,
            double d => d != 0,
            TomlArray a => a.Count > 0,
            TomlTableArray a => a.Count > 0,
            TomlTable t => t.Count > 0,
            _ => true,
        };

    /// <summary>Python's str() of a setting, for the settings that are text.</summary>
    private static string Str(object? value, string key) => value switch
    {
        string s => s,
        long l => l.ToString(CultureInfo.InvariantCulture),
        bool b => b ? "True" : "False",
        _ => throw new PyValueError($"{key} must be text."),
    };

    /// <summary>Python's int() of a setting: whole numbers, decimals truncated, or digits in text.</summary>
    private static int Int(object? value, string key) => value switch
    {
        long l when l is >= int.MinValue and <= int.MaxValue => (int)l,
        double d when double.IsFinite(d) && Math.Abs(d) < int.MaxValue => (int)Math.Truncate(d),
        bool b => b ? 1 : 0,
        string s when int.TryParse(PyStr.Strip(s), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => throw new PyValueError($"{key} must be a whole number."),
    };

    private static List<string> Strings(object? value, string key) => value switch
    {
        TomlArray array => array.Select(item => Str(item, key)).ToList(),
        _ => throw new PyValueError($"{key} must be a list, as [\"python\", \"commit.py\"]."),
    };
}
