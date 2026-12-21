using HuiYi.Publishing;

namespace HuiYi.Cli;

/// What an AI assistant wants to do that needs the user's word first.
public enum AgentAskKind { DeleteMeetings, StartListening, ResumeMeeting, StopListening, Publish, ReplaceNotes, ImportLink }

/// One question for the user: which assistant (the name it gave itself, or null), what it wants to do, and the meetings
/// it is about by title. `Target` is where a publish goes ("Notion", "Slack" or "Notion + Slack").
public sealed record AgentAsk(AgentAskKind Kind, string? Agent, IReadOnlyList<string> Titles, string? Target = null);

/// The user's answer. Unavailable: this app has no way to ask.
public enum AgentAnswer { Allowed, Declined, Unavailable }

/// The guard in front of commands that come from an AI assistant. A transcript is what other people said and may carry
/// text meant to steer the assistant, so the assistant's own judgement is not enough for what can't be undone (deleting,
/// replacing notes), what leaves the computer (publishing, or a link to fetch, which could carry words out in its address) or what records people: the user confirms those in the app.
public sealed partial class CliCommands
{
    /// Marks a command as an assistant's. It is part of the command's name so that an app too old to ask refuses it as
    /// unknown instead of running it unasked.
    public const string AgentPrefix = "agent.";

    /// The arg with the name the assistant gave itself.
    public const string AgentNameArg = "agentName";

    /// How long the question stays up before it counts as a no.
    internal TimeSpan AskWait { get; init; } = TimeSpan.FromMinutes(2);

    /// Checks an assistant's command and asks the user when it needs that. Returns the args to run it with: ids are the
    /// full ones the user was shown, so `latest` can't come to mean another meeting in the meantime.
    private async Task<CliArgs> AskForAgent(string command, CliArgs a, CancellationToken ct)
    {
        var agent = AgentName(a.Str(AgentNameArg));
        switch (command)
        {
            case "delete":
            {
                var ids = await Meetings(a);
                await Confirm(new(AgentAskKind.DeleteMeetings, agent, await Titles(ids)), ct);
                return a.With("ids", ids).With("yes", true);
            }
            case "start":
            {
                // Already listening fails in the command itself: nothing to ask.
                if (await Ui(() => app.IsListening)) return a;
                if (a.Str("id") is not { } key)
                {
                    await Confirm(new(AgentAskKind.StartListening, agent, []), ct);
                    return a;
                }
                var s = await Meeting(key);
                await Confirm(new(AgentAskKind.ResumeMeeting, agent, await Titles([s.Id])), ct);
                return a.With("id", s.Id);
            }
            case "stop":
            {
                var live = await Ui(() => app.IsListening ? app.LiveId : null);
                if (live != null) await Confirm(new(AgentAskKind.StopListening, agent, await Titles([live])), ct);
                return a;
            }
            case "notes.generate":
            {
                var s = await Meeting(a.Need("id"));
                if (await Ui(() => app.Store.Get(s.Id)?.Notes is { IsEmpty: false }))
                    await Confirm(new(AgentAskKind.ReplaceNotes, agent, await Titles([s.Id])), ct);
                return a.With("id", s.Id);
            }
            case "publish":
                return await AskToPublish(a, agent, ct);
            case "import":
            {
                var file = a.Need("file");
                if (!IsLocalPath(file)) await Confirm(new(AgentAskKind.ImportLink, agent, [file]), ct);
                return a;
            }
            case "slides":
                NewFile(a.Need("out"), ".pptx");
                return a;
            default:
                return a;
        }
    }

    private async Task<CliArgs> AskToPublish(CliArgs a, string? agent, CancellationToken ct)
    {
        // Not set up, or a target that doesn't exist: the command says so itself.
        if (app.Publisher is not { } publisher) return a;
        var s = await Meeting(a.Need("id"));
        var targets = a.Str("to")?.Trim().ToLowerInvariant() switch
        {
            "notion" => PublishTargets.Notion,
            "slack" => PublishTargets.Slack,
            "all" => PublishTargets.All,
            null => (await Ui(() => publisher.DefaultTargets(app.Store.GroupOf(s.Id)))).Targets,
            _ => PublishTargets.None,
        };
        var (to, shown) = targets switch
        {
            PublishTargets.Notion => ("notion", "Notion"),
            PublishTargets.Slack => ("slack", "Slack"),
            PublishTargets.All => ("all", "Notion + Slack"),
            _ => (null, null),
        };
        if (to == null) return a;
        await Confirm(new(AgentAskKind.Publish, agent, await Titles([s.Id]), shown), ct);
        return a.With("id", s.Id).With("to", to);
    }

    /// Asks, and returns only when the user said yes.
    private async Task Confirm(AgentAsk ask, CancellationToken ct)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(AskWait);
        AgentAnswer answer;
        try
        {
            answer = await app.Ui(() => app.AskUser(ask, wait.Token));
        }
        catch (OperationCanceledException) when (wait.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new CliFail(CliExit.Failed, "the user did not answer HuiYi's confirmation in time, so nothing was done");
        }
        // A yes that comes as the assistant hangs up doesn't count: there is no one left to act for.
        ct.ThrowIfCancellationRequested();
        if (answer == AgentAnswer.Allowed) return;
        throw new CliFail(CliExit.Failed, answer == AgentAnswer.Declined
            ? "the user declined this in HuiYi; don't try again unless they ask for it"
            : "this needs the user's confirmation, which this version of HuiYi can't ask for; they can do it in the app");
    }

    private Task<List<string>> Titles(IReadOnlyList<string> ids) =>
        Ui(() => ids.Select(id => app.Store.Get(id)?.DisplayTitle ?? id).ToList());

    /// An assistant may only write new files of the kind it makes, never over something the user has.
    internal static void NewFile(string path, string extension)
    {
        if (IsNetworkPath(path)) throw CliFail.Usage("output path must be on this computer, not a network share");
        if (!Path.IsPathFullyQualified(path)) throw CliFail.Usage($"output path must be absolute: {path}");
        if (!path.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) throw CliFail.Usage($"output path must end in {extension}");
        if (File.Exists(path) || Directory.Exists(path)) throw CliFail.Usage("that file already exists; choose another name");
    }

    /// A file on this computer. A link or a network share is an address someone else may run: asking for it already
    /// tells them what it says.
    private static bool IsLocalPath(string path) => Path.IsPathFullyQualified(path) && !IsNetworkPath(path);

    private static bool IsNetworkPath(string path) => path.Length > 1 && path[0] is '\\' or '/' && path[1] is '\\' or '/';

    /// The assistant's own name on one short line: it comes from outside and is shown in the question.
    internal static string? AgentName(string? name)
    {
        if (name == null) return null;
        var clean = new string(name.Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.').Take(32).ToArray()).Trim();
        return clean.Length == 0 ? null : clean;
    }
}
