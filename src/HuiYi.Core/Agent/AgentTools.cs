using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using HuiYi.Cli;

namespace HuiYi.Agent;

/// What an action gave back, as text for the model; with `IsError`, why it failed.
public sealed record AgentResult(string Text, bool IsError = false);

/// Runs the actions of AgentAction for an assistant: reads come from the data folder, everything else goes to the app as
/// an `agent.` command, where the user is asked when it matters.
public sealed class AgentTools
{
    /// Sends the app a command and returns its exit code; `launch` lets it start the app when it isn't running.
    private delegate Task<int> Sender(CliRequest request, bool launch, Action<CliMessage> onMessage, CancellationToken ct);

    private readonly string roaming;
    private readonly Sender send;
    private readonly Func<Task>? beforeRead;

    /// For another process (`huiyi mcp`): commands go over the app's channel. `launchApp` starts the app.
    public AgentTools(string roaming, Func<Task>? launchApp)
    {
        this.roaming = roaming;
        send = (r, launch, onMessage, ct) => new CliClient(roaming, launch ? launchApp : null).RunAsync(r, onMessage, ct);
    }

    /// For the assistant inside the app: the same commands with the same questions to the user, without the detour.
    public AgentTools(ICliApp app, string roaming)
    {
        this.roaming = roaming;
        var commands = new CliCommands(app);
        send = async (r, _, onMessage, ct) =>
        {
            var code = CliExit.Ok;
            await commands.Run(r, m =>
            {
                if (m.Kind == "error") code = m.Code == CliExit.Ok ? CliExit.Failed : m.Code;
                onMessage(m);
                return Task.CompletedTask;
            }, ct);
            return code;
        };
        // Reads come from the data folder: write out what the windows have changed first.
        beforeRead = () => app.Ui(() =>
        {
            app.Store.Flush();
            return Task.FromResult(true);
        });
    }

    private const int MeetingsShown = 20;
    private const int HitsShown = 30;
    private const int LinesShown = 300;
    private const int MaxLines = 1000;

    /// Compact: every space costs the model's context.
    private static readonly JsonSerializerOptions Compact = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// The arguments whose names differ between the tool and the app's command.
    private static readonly Dictionary<string, string> WireNames = new()
    {
        ["path"] = "out", ["keep_audio"] = "keepAudio", ["resume_id"] = "id",
    };

    /// The name the assistant gave itself, shown when the user is asked.
    public string? AgentName { get; set; }

    /// The longest result to give back, in characters; a transcript stops there and says where to go on.
    public int MaxChars { get; set; } = 60_000;

    /// Runs one action. Failures come back as a result the model can read, never as an exception, except cancellation.
    public async Task<AgentResult> Run(string name, IReadOnlyDictionary<string, JsonElement> args, Action<double>? progress, CancellationToken ct)
    {
        try
        {
            var action = AgentAction.Find(name) ?? throw CliFail.Usage($"unknown tool: {name}");
            var given = Given(action, args);
            if (action.Wire != null) return Cut(await Send(action, given, progress, ct));
            if (beforeRead != null) await beforeRead();
            return Cut(new AgentResult(await Task.Run(() => Read(name, new CliArgs(given)), ct)));
        }
        catch (CliFail f)
        {
            return new AgentResult(Reason(f.Message, f.Details), true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new AgentResult($"could not read HuiYi's data ({e.GetType().Name})", true);
        }
    }

    private AgentResult Cut(AgentResult r) => r.Text.Length <= MaxChars ? r
        : r with { Text = r.Text[..MaxChars] + "\n(cut here: too long; ask for less, for example with limit)" };

    /// The arguments without the optional ones a model filled in with null or "" (many do), all of them known.
    private static Dictionary<string, JsonElement> Given(AgentAction action, IReadOnlyDictionary<string, JsonElement> args)
    {
        var known = action.Schema.GetProperty("properties");
        var given = new Dictionary<string, JsonElement>();
        foreach (var (key, value) in args)
        {
            if (!known.TryGetProperty(key, out _)) throw CliFail.Usage($"unknown argument: {key}");
            if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) continue;
            if (value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(value.GetString())) continue;
            given[key] = value;
        }
        if (action.Schema.TryGetProperty("required", out var required))
            foreach (var r in required.EnumerateArray())
                if (!given.ContainsKey(r.GetString()!)) throw CliFail.Usage($"missing argument: {r.GetString()}");
        return given;
    }

    private async Task<AgentResult> Send(AgentAction action, Dictionary<string, JsonElement> given, Action<double>? progress, CancellationToken ct)
    {
        var args = given.ToDictionary(kv => WireNames.GetValueOrDefault(kv.Key, kv.Key), kv => kv.Value);
        // The app reads an empty group as "out of any group", like the command line's `--group none`.
        if (action.Wire == "move" && new CliArgs(given).Str("group") is { } g && g.Trim().Equals("none", StringComparison.OrdinalIgnoreCase))
            args["group"] = JsonSerializer.SerializeToElement("");
        if (AgentName != null) args[CliCommands.AgentNameArg] = JsonSerializer.SerializeToElement(AgentName);
        // Looking at or ending a recording makes no sense for an app that isn't there: those don't start it.
        var launch = action.Wire is not ("status" or "stop");
        CliMessage? end = null;
        var code = await send(new CliRequest(CliCommands.AgentPrefix + action.Wire, args), launch, m =>
        {
            if (m.IsFinal) end = m;
            else if (m is { Kind: "progress", Data: { ValueKind: JsonValueKind.Number } n }) progress?.Invoke(n.GetDouble());
        }, ct);
        if (code == CliExit.Unreachable && action.Wire == "status") return new AgentResult("""{"running":false}""");
        if (code != CliExit.Ok) return new AgentResult(Reason(Explain(end?.Text ?? "failed", code), end?.Data), true);
        if (end?.Data is not { } data) return new AgentResult("done");
        if (action.Wire == "notes.generate" && data.TryGetProperty("id", out var id) && id.GetString() is { } written)
            return new AgentResult(CliFormat.Notes(Meeting(new CliQuery(roaming), written), "md"));
        if (action.Wire == "ask" && data.TryGetProperty("answer", out var answer)) return new AgentResult(answer.GetString() ?? "");
        return new AgentResult(JsonSerializer.Serialize(data, Compact));
    }

    private static string Explain(string text, int code) => code switch
    {
        CliExit.Unreachable => text + "; ask the user to open HuiYi",
        // The app that is running is older than this tool and has no assistant commands.
        CliExit.Usage when text.StartsWith("unknown command: " + CliCommands.AgentPrefix, StringComparison.Ordinal) =>
            "the running HuiYi is an older version; ask the user to quit it and open it again",
        _ => text,
    };

    private static string Reason(string text, object? details) =>
        details == null ? text : text + "\n" + JsonSerializer.Serialize(details, Compact);

    private string Read(string name, CliArgs a)
    {
        var query = new CliQuery(roaming);
        switch (name)
        {
            case "list_meetings": return List(query, a);
            case "get_meeting": return Show(query, Meeting(query, a.Need("id")));
            case "read_transcript": return Transcript(Meeting(query, a.Need("id")), Int(a, "offset", 0), Math.Min(Int(a, "limit", LinesShown), MaxLines));
            case "read_notes":
                var s = Meeting(query, a.Need("id"));
                if (s.Notes is not { IsEmpty: false }) throw new CliFail(CliExit.NotFound, "this meeting has no notes yet; generate_notes writes them");
                return CliFormat.Notes(s, "md");
            case "search_transcripts":
                return Json(query.Search(a.Need("text"), Int(a, "limit", HitsShown))
                    .Select(h => new { h.MeetingId, h.Title, Time = TranscriptExport.Clock(h.T), h.Speaker, h.Text }));
            case "list_todos":
                return Json(query.Todos(a.Str("id") is { } id ? Meeting(query, id).Id : null, a.Flag("include_done")));
            case "list_groups": return Json(query.Groups().Select(g => new { g.Group.Id, g.Group.Name, Meetings = g.Count }));
            case "list_templates": return Json(query.Templates().Select(t => new { t.Id, t.Name }));
            default: throw CliFail.Usage($"unknown tool: {name}");
        }
    }

    private static string List(CliQuery query, CliArgs a)
    {
        DateTime? since = null;
        if (a.Str("since") is { } text)
        {
            if (!DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                throw CliFail.Usage("since must look like 2026-01-31");
            since = day;
        }
        var group = a.Str("group") is { } key ? Group(query, key).Id : null;
        var filter = new CliFilter(group, a.Flag("archived"), false, a.Str("search"), since, Int(a, "limit", MeetingsShown));
        return Json(query.Meetings(filter).Select(s => Row(query, s)));
    }

    private static object Row(CliQuery query, Session s) => new
    {
        s.Id, Title = s.DisplayTitle, StartedAt = Iso(s.StartedAt), Minutes = (int)Math.Round(s.Duration.TotalMinutes),
        Group = query.GroupFor(s)?.Name, HasNotes = s.Notes is { IsEmpty: false },
    };

    private static string Show(CliQuery query, Session s)
    {
        var who = Speakers(s);
        return Json(new
        {
            s.Id, Title = s.DisplayTitle, StartedAt = Iso(s.StartedAt), Minutes = (int)Math.Round(s.Duration.TotalMinutes),
            Group = query.GroupFor(s)?.Name, s.TemplateId, Speakers = s.Lines.Select(who).Where(x => x.Length > 0).Distinct(),
            Lines = s.Lines.Count, HasNotes = s.Notes is { IsEmpty: false },
        });
    }

    private string Transcript(Session s, int offset, int limit)
    {
        var who = Speakers(s);
        var sb = new StringBuilder();
        var next = offset;
        foreach (var l in s.Lines.Skip(offset).Take(limit))
        {
            // Room for the line about where to go on; at least one line, or it would never get anywhere.
            if (next > offset && sb.Length + l.Src.Length + (l.Dst?.Length ?? 0) + 160 > MaxChars) break;
            next++;
            sb.Append('[').Append(TranscriptExport.Clock(l.T)).Append("] ").Append(who(l)).Append(": ").Append(l.Src).Append('\n');
            if (!string.IsNullOrEmpty(l.Dst)) sb.Append("    ").Append(l.Dst).Append('\n');
        }
        if (next < s.Lines.Count) sb.Append($"(lines {offset}-{next - 1} of {s.Lines.Count}; go on with offset {next})");
        else if (sb.Length == 0) sb.Append($"(no lines from {offset} on; the transcript has {s.Lines.Count})");
        return sb.ToString();
    }

    private static Func<TranscriptLine, string> Speakers(Session s)
    {
        var numbers = SpeakerLabels.Numbers(s);
        var names = SpeakerLabels.Names(s);
        var mode = SpeakerLabels.DisplayModeOf(s, SpeakerDisplayMode.Name);
        return l => SpeakerLabels.Who(l, numbers, names, mode);
    }

    private static Session Meeting(CliQuery query, string key)
    {
        var r = query.Meeting(key);
        if (r.Value != null) return r.Value;
        if (r.Candidates.Count > 1)
            throw new CliFail(CliExit.NotFound, $"several meetings match: {key}", r.Candidates.Select(s => new { s.Id, Title = s.DisplayTitle }));
        throw new CliFail(CliExit.NotFound, $"meeting not found: {key}");
    }

    private static SessionGroup Group(CliQuery query, string key)
    {
        var r = query.Group(key);
        if (r.Value != null) return r.Value;
        throw new CliFail(CliExit.NotFound, r.Candidates.Count > 1 ? $"several groups match: {key}" : $"group not found: {key}",
            r.Candidates.Count > 1 ? r.Candidates.Select(g => new { g.Id, g.Name }) : null);
    }

    private static int Int(CliArgs a, string name, int fallback) =>
        a.Has(name) ? a.NeedInt(name) is var n and >= 0 ? n : throw CliFail.Usage($"{name} must not be negative") : fallback;

    private static string Iso(DateTime t) => t.ToLocalTime().ToString("yyyy-MM-dd'T'HH:mmzzz", CultureInfo.InvariantCulture);

    private static string Json(object value) => JsonSerializer.Serialize(value, Compact);
}
