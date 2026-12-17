using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HuiYi;

/// One short tip from the live meeting coach (会中助理): a question to ask, a suggestion, a risk, or
/// a note that the talk has drifted from the agenda.
public sealed class CoachTip
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    /// "question", "suggestion", "risk" or "offtopic".
    public string Kind { get; set; } = "suggestion";
    public string Text { get; set; } = "";
    /// Seconds into the meeting the tip is about, when the model said.
    public double? At { get; set; }
    /// "new", "asked" (the user used it) or "ignored".
    public string State { get; set; } = CoachTipStates.New;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public static class CoachTipStates
{
    public const string New = "new";
    public const string Asked = "asked";
    public const string Ignored = "ignored";
}

/// What the coach keeps for one meeting, in `coach.json` beside `session.json` (which stays as
/// Cicada writes it).
public sealed class CoachRecord
{
    public string Agenda { get; set; } = "";
    public List<CoachTip> Tips { get; set; } = [];

    public const string FileName = "coach.json";

    public static CoachRecord Load(string folder)
    {
        try
        {
            var path = Path.Combine(folder, FileName);
            if (File.Exists(path))
                return JsonSerializer.Deserialize<CoachRecord>(File.ReadAllText(path), Json.Options) ?? new();
        }
        catch (Exception e)
        {
            Log.Debug($"coach: record unreadable ({e.GetType().Name})");
        }
        return new();
    }

    public void Save(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, FileName);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json.Options));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception e)
        {
            Log.Debug($"coach: save failed ({e.GetType().Name})");
        }
    }
}

/// The coach's prompt, its lenient parser, and the rules for when to ask and what counts as a repeat.
public static class CoachPrompt
{
    public static readonly string[] Kinds = ["question", "suggestion", "risk", "offtopic"];
    /// How much of the meeting the model sees: the last eight minutes.
    public const double Window = 8 * 60;
    public const int MaxNew = 3;
    public const int MaxChars = 60;
    /// Lines that must arrive between two automatic runs.
    public const int MinNewLines = 3;

    /// An automatic run is due when the interval has passed and at least three new lines came in.
    public static bool Due(int lineCount, int linesAtLastRun, DateTime now, DateTime lastRun, TimeSpan interval) =>
        lineCount - linesAtLastRun >= MinNewLines && now - lastRun >= interval;

    public static int ClampInterval(int seconds) => Math.Clamp(seconds <= 0 ? 75 : seconds, 45, 300);

    /// Unfinished to-dos of earlier meetings in the same group, newest meeting first ("上次未完成").
    public static List<string> Carried(SessionStore store, string sessionId, int max = 10)
    {
        var group = store.GroupOf(sessionId);
        var me = store.Get(sessionId);
        if (group == null || me == null) return [];
        var list = new List<string>();
        foreach (var s in store.All.Where(s => s.Id != sessionId && s.StartedAt < me.StartedAt && store.GroupOf(s.Id) == group)
                     .OrderByDescending(s => s.StartedAt))
        {
            if (s.Notes == null) continue;
            foreach (var item in TodoCenter.Items(s.Notes).Where(i => i.Done != true))
            {
                var text = item.Owner is { } o ? $"{item.Text}（{o}）" : item.Text;
                if (!list.Contains(text)) list.Add(text);
                if (list.Count >= max) return list;
            }
        }
        return list;
    }

    /// The system message: agenda, carried to-dos, the notes so far, the recent transcript and the
    /// tips already shown (with what the user did with them), so the model does not repeat itself.
    public static string Build(string? agenda, IReadOnlyList<string> carried, MeetingNotes? notes,
        IReadOnlyList<TranscriptLine> lines, IReadOnlyList<CoachTip> shown, IReadOnlyDictionary<int, string>? names = null)
    {
        var p = new StringBuilder();
        p.Append("You are a discreet coach sitting beside the user (\"你\") in a meeting that is going on now. ");
        p.Append("Give a few short, actionable tips the user can use in the next minutes: a question worth asking, a suggestion, a risk to raise, or a note that the talk has drifted off the agenda.\n\n");
        if (!string.IsNullOrWhiteSpace(agenda))
            p.Append("Agenda for this meeting (from the user):\n").Append(agenda.Trim()).Append("\n\n");
        if (carried.Count > 0)
            p.Append("Unfinished to-dos from earlier meetings of this group (上次未完成):\n")
             .Append(string.Join("\n", carried.Select(c => "- " + c))).Append("\n\n");
        if (notes != null && !notes.IsEmpty)
        {
            p.Append("Notes so far:\n");
            if (notes.Summary.Length > 0) p.Append(notes.Summary).Append('\n');
            foreach (var t in notes.Topics.TakeLast(6)) p.Append($"- {t.Title}: {t.Summary}\n");
            foreach (var part in notes.Parts())
                foreach (var i in part.Items.Take(6)) p.Append($"- [{part.Title}] {i.Text}\n");
            p.Append('\n');
        }
        var last = lines.Count == 0 ? 0 : lines[^1].T;
        var recent = lines.Where(l => l.T >= last - Window).ToList();
        var numbers = SpeakerLabels.Numbers(lines);
        names ??= new Dictionary<int, string>();
        p.Append("Recent transcript ([mm:ss] since the start, speaker, text; speech recognition makes mistakes):\n");
        foreach (var l in recent)
        {
            var who = l.Speaker == "me" ? "你"
                : numbers.TryGetValue(l.Id, out var n) ? (names.TryGetValue(n, out var nm) ? nm : $"发言人{n}") : "对方";
            p.Append($"[{TranscriptExport.Clock(l.T)}] {who}: {l.Src}\n");
        }
        if (shown.Count > 0)
        {
            p.Append("\nTips already shown (never repeat these or say the same thing in other words; state: new = not acted on yet, asked = the user used it, ignored = the user did not want it, so avoid that line of thought):\n");
            foreach (var t in shown.TakeLast(20)) p.Append($"- [{t.State}] {t.Text}\n");
        }
        return p.ToString();
    }

    public static string Instruction(string language) =>
        "Return JSON only: {\"tips\":[{\"kind\":\"question|suggestion|risk|offtopic\",\"text\":\"...\",\"at\":seconds}]}. " +
        $"At most {MaxNew} new tips, each at most 40 characters, written in {language}. " +
        "at = the second of the transcript line the tip is about (a number), or null. " +
        "Only tips grounded in what was said or in the agenda; offtopic only when the talk has clearly left the agenda. " +
        "Return {\"tips\":[]} when nothing useful is new.";

    /// Lenient: mended JSON, a bare array, missing kinds; null only when nothing can be read.
    public static List<CoachTip>? Parse(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        JsonArray? arr = null;
        var a = raw.IndexOf('{');
        var b = raw.LastIndexOf('}');
        var bare = raw.IndexOf('[');
        // A bare array of tips (some models drop the wrapper): read it as the tips.
        var isBare = bare >= 0 && (a < 0 || bare < a);
        if (!isBare && a >= 0 && b > a && JsonMend.Object(raw[a..(b + 1)], out var mended) is { } root)
        {
            if (mended != null) Log.Debug($"coach: reply JSON mended ({mended})");
            arr = root["tips"] as JsonArray;
            if (arr == null) return root.ContainsKey("tips") ? [] : null;
        }
        else
        {
            var e = raw.LastIndexOf(']');
            if (isBare && e > bare && JsonMend.Object("{\"tips\":" + raw[bare..(e + 1)] + "}", out _) is { } wrapped)
                arr = wrapped["tips"] as JsonArray;
            if (arr == null) return null;
        }
        static string Str(JsonNode? v) => v is JsonValue jv && jv.TryGetValue<string>(out var s) ? s.Trim() : "";
        static double? Num(JsonNode? v)
        {
            if (v is not JsonValue jv) return null;
            if (jv.TryGetValue<double>(out var d)) return d;
            if (jv.TryGetValue<string>(out var s) && double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out d)) return d;
            return null;
        }
        var list = new List<CoachTip>();
        foreach (var x in arr)
        {
            var text = x is JsonObject o ? Str(o["text"]) : Str(x);
            if (text.Length == 0) continue;
            if (text.Length > MaxChars) text = text[..(MaxChars - 1)] + "…";
            var kind = x is JsonObject k ? Str(k["kind"]).ToLowerInvariant() : "";
            var at = x is JsonObject t ? Num(t["at"]) : null;
            list.Add(new CoachTip
            {
                Kind = Kinds.Contains(kind) ? kind : "suggestion",
                Text = text,
                At = at is { } v && v >= 0 ? v : null,
            });
        }
        return list;
    }

    /// The new tips that are not repeats of earlier ones or of each other, at most three.
    public static List<CoachTip> Fresh(IReadOnlyList<CoachTip> existing, IEnumerable<CoachTip> incoming)
    {
        var kept = new List<CoachTip>();
        foreach (var t in incoming)
        {
            if (existing.Any(e => Similar(e.Text, t.Text)) || kept.Any(k => Similar(k.Text, t.Text))) continue;
            kept.Add(t);
            if (kept.Count >= MaxNew) break;
        }
        return kept;
    }

    /// Near-identical: the same after dropping punctuation, one inside the other, or most of their
    /// words shared (each Chinese, Japanese or Korean character counts as a word).
    public static bool Similar(string a, string b)
    {
        var x = Normal(a);
        var y = Normal(b);
        if (x.Length == 0 || y.Length == 0) return x == y;
        if (x == y) return true;
        var (shortText, longText) = x.Length <= y.Length ? (x, y) : (y, x);
        if (shortText.Length >= 6 && longText.Contains(shortText, StringComparison.Ordinal)) return true;
        var wx = Words(a);
        var wy = Words(b);
        if (wx.Count == 0 || wy.Count == 0) return false;
        var rest = wy.ToList();
        var shared = 0;
        foreach (var w in wx)
            if (rest.Remove(w)) shared++;
        return 2.0 * shared / (wx.Count + wy.Count) >= 0.75;
    }

    private static string Normal(string s) =>
        new string(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static List<string> Words(string s)
    {
        var list = new List<string>();
        var word = new StringBuilder();
        void Flush()
        {
            if (word.Length > 0) list.Add(word.ToString());
            word.Clear();
        }
        foreach (var c in s.ToLowerInvariant())
        {
            if (c >= '\u2E80' && char.IsLetterOrDigit(c)) { Flush(); list.Add(c.ToString()); }
            else if (char.IsLetterOrDigit(c)) word.Append(c);
            else Flush();
        }
        Flush();
        return list;
    }
}

/// The live meeting coach: about every 75 s, when at least three new lines came in, one AI call
/// gets up to three new short tips for the user. Modelled on NotesEngine: UI-free, raises
/// `Changed` on worker threads, a failure only shows as a status and never crashes the meeting.
/// The debug log holds counts and timings only.
public sealed class CoachEngine
{
    public enum State { Idle, Updating, Off, NoKey, RateLimited, Failed }

    private static readonly TimeSpan CoachTimeout = TimeSpan.FromSeconds(60);
    private const int MaxTips = 60;

    private readonly AiClient ai;
    private readonly SessionStore store;
    private readonly object gate = new();
    private Timer? timer;
    private string? sessionId;
    private CoachRecord record = new();
    private List<string> carried = [];
    private int linesAtLastRun;
    private DateTime lastRun;
    private int failures;
    private int inFlight;

    public event Action? Changed;
    /// The language tips are written in (English name), the notes' language.
    public Func<string> Language { get; set; } = () => "Simplified Chinese";
    /// 会中助理 on: off, nothing is sent.
    public Func<bool> On { get; set; } = () => true;
    public Func<int> IntervalSeconds { get; set; } = () => 75;
    /// Speaker names to use in the prompt (empty for meetings shown by number only).
    public Func<Session, IReadOnlyDictionary<int, string>> Names { get; set; } = _ => new Dictionary<int, string>();
    /// The clock, replaceable in tests.
    public Func<DateTime> Now { get; set; } = () => DateTime.Now;

    public State Status { get; private set; } = State.Idle;
    /// The meeting whose tips are shown (kept after it ends so the tab still shows them).
    public string? ShownId { get; private set; }
    public bool IsBusy => Volatile.Read(ref inFlight) == 1;

    public CoachEngine(AiClient ai, SessionStore store)
    {
        this.ai = ai;
        this.store = store;
    }

    /// Newest first.
    public IReadOnlyList<CoachTip> Tips
    {
        get { lock (gate) return record.Tips.AsEnumerable().Reverse().ToList(); }
    }

    public string Agenda
    {
        get { lock (gate) return record.Agenda; }
    }

    /// 上次未完成: unfinished to-dos of earlier meetings in the same group.
    public IReadOnlyList<string> Carried
    {
        get { lock (gate) return carried.ToList(); }
    }

    public void Begin(string id)
    {
        lock (gate)
        {
            sessionId = id;
            ShownId = id;
            record = Load(id);
            carried = SafeCarried(id);
            linesAtLastRun = store.LinesOf(id).Count;
            lastRun = Now();
            failures = 0;
            Status = !On() ? State.Off : ai.HasKey ? State.Idle : State.NoKey;
            timer?.Dispose();
            timer = new Timer(_ => Tick(), null, 5000, 5000);
        }
        Changed?.Invoke();
    }

    public void Finish()
    {
        lock (gate)
        {
            timer?.Dispose();
            timer = null;
            if (sessionId is { } id) Save(id);
            sessionId = null;
            if (Status == State.Updating) Status = State.Idle;
        }
        Changed?.Invoke();
    }

    /// 刷新: ask now, whatever the cadence, if there is anything said.
    public void RefreshNow()
    {
        string? id;
        lock (gate) id = sessionId;
        if (id == null) return;
        if (ai.HasKey && ai.State == AiClient.KeyState.Invalid) ai.Refresh();
        _ = Run(id);
    }

    public void SetAgenda(string text)
    {
        lock (gate)
        {
            record.Agenda = text.Trim();
            if (ShownId is { } id) Save(id);
        }
        Changed?.Invoke();
    }

    public void SetTipState(string tipId, string state)
    {
        lock (gate)
        {
            var tip = record.Tips.FirstOrDefault(t => t.Id == tipId);
            if (tip == null) return;
            tip.State = tip.State == state ? CoachTipStates.New : state;
            if (ShownId is { } id) Save(id);
        }
        Changed?.Invoke();
    }

    private void Tick()
    {
        string? id;
        bool due;
        var switchedOff = false;
        lock (gate)
        {
            id = sessionId;
            if (id == null || IsBusy) return;
            if (!On())
            {
                switchedOff = Status != State.Off;
                Status = State.Off;
                due = false;
            }
            else
            {
                if (Status == State.Off) Status = ai.HasKey ? State.Idle : State.NoKey;
                // After failures wait longer each time (up to 5 minutes) so a slow service isn't kept busy.
                var interval = TimeSpan.FromSeconds(CoachPrompt.ClampInterval(IntervalSeconds()) * Math.Pow(2, Math.Min(failures, 2)));
                due = CoachPrompt.Due(store.LinesOf(id).Count, linesAtLastRun, Now(), lastRun, TimeSpan.FromSeconds(Math.Min(300, interval.TotalSeconds)));
            }
        }
        if (switchedOff) Changed?.Invoke();
        if (due) _ = Run(id);
    }

    /// One coach call for the meeting. Public for tests and the 刷新 button.
    public async Task Run(string id)
    {
        if (Interlocked.CompareExchange(ref inFlight, 1, 0) != 0) return;
        var started = DateTime.Now;
        try
        {
            if (!On()) { Status = State.Off; return; }
            if (!ai.HasKey) { Status = State.NoKey; return; }
            var session = store.Get(id);
            var lines = store.LinesOf(id);
            if (session == null || lines.Count == 0) return;
            string content;
            lock (gate)
            {
                linesAtLastRun = lines.Count;
                lastRun = Now();
                // A copy: the live session keeps changing on other threads.
                var view = new Session { Id = session.Id, Lines = lines, VoiceNames = session.VoiceNames, VoiceGuesses = session.VoiceGuesses, SpeakerDisplay = session.SpeakerDisplay };
                content = CoachPrompt.Build(record.Agenda, carried, session.Notes, lines, record.Tips, Names(view));
            }
            Status = State.Updating;
            Changed?.Invoke();
            var raw = await ai.Chat(content, CoachPrompt.Instruction(Language()), AiClient.Priority.Notes, json: true, timeout: CoachTimeout);
            var parsed = CoachPrompt.Parse(raw);
            if (parsed == null)
            {
                failures++;
                Status = State.Failed;
                Log.Debug($"coach: unreadable reply ({raw.Length} chars)");
                return;
            }
            int added;
            lock (gate)
            {
                var fresh = CoachPrompt.Fresh(record.Tips, parsed);
                // Only the live meeting's record takes them: it may have ended and another begun.
                if (ShownId == id)
                {
                    record.Tips.AddRange(fresh);
                    if (record.Tips.Count > MaxTips) record.Tips.RemoveRange(0, record.Tips.Count - MaxTips);
                    Save(id);
                }
                added = fresh.Count;
            }
            failures = 0;
            Status = State.Idle;
            Log.Debug($"coach: {parsed.Count} tips back, {added} new, {lines.Count} lines, {(int)(DateTime.Now - started).TotalMilliseconds} ms");
        }
        catch (AiException e)
        {
            failures++;
            Status = e.Failure switch
            {
                AiFailure.NoKey => State.NoKey,
                AiFailure.RateLimited => State.RateLimited,
                _ => State.Failed,
            };
            Log.Debug($"coach: failed {e.Failure} ({failures} in a row)");
        }
        catch (Exception e)
        {
            failures++;
            Status = State.Failed;
            Log.Debug($"coach: failed {e.GetType().Name}");
        }
        finally
        {
            Volatile.Write(ref inFlight, 0);
            Changed?.Invoke();
        }
    }

    /// Shows a stored meeting's agenda and tips (developer snapshot, records).
    public void Show(string id)
    {
        lock (gate)
        {
            ShownId = id;
            record = Load(id);
            carried = SafeCarried(id);
        }
        Changed?.Invoke();
    }

    private CoachRecord Load(string id)
    {
        try { return CoachRecord.Load(store.SessionFolder(id)); }
        catch (ArgumentException) { return new(); }
    }

    private void Save(string id)
    {
        try { record.Save(store.SessionFolder(id)); }
        catch (ArgumentException) { }
    }

    private List<string> SafeCarried(string id)
    {
        try { return CoachPrompt.Carried(store, id); }
        catch (Exception e)
        {
            Log.Debug($"coach: carried to-dos unavailable ({e.GetType().Name})");
            return [];
        }
    }
}
