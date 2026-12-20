namespace HuiYi.Cli;

/// What a running app offers the `huiyi` tool: its live objects plus the few actions only the app can take (listening,
/// importing, deleting with its players let go). The Windows and Mac apps implement it; CliCommands is written once
/// against it. CliCommands runs every call that changes the store, drives NotesEngine, listening or settings through
/// `Ui`, so implementations need not be thread-safe beyond what SessionStore already is.
public interface ICliApp
{
    /// The app's in-memory meetings: newer than the files on disk while edits wait to be flushed.
    SessionStore Store { get; }

    /// The app's notes engine, also used for notes asked for from the tool.
    NotesEngine Notes { get; }

    /// The app's AI service (keys stay in the app; nothing about them crosses the channel).
    AiClient Ai { get; }

    /// The AI service that writes slide decks; the app's own service unless the app names another.
    AiClient SlidesAi => Ai;

    /// The app's translator, as set up in its settings.
    TranslationService Translator { get; }

    /// The app's current settings.
    AppSettings Settings { get; }

    /// The app's version, for `status`.
    string Version { get; }

    /// True while a meeting is being recorded.
    bool IsListening { get; }

    /// The id of the meeting being recorded, if any.
    string? LiveId { get; }

    /// Runs `work` on the app's UI thread and returns its result; the tool's requests arrive on pool threads.
    Task<T> Ui<T>(Func<Task<T>> work);

    /// Starts recording, a new meeting or (with `resumeId`) continuing an earlier one. False when it couldn't start.
    Task<bool> StartListening(string? resumeId);

    /// Stops recording, the way the app's own stop button does.
    Task StopListening();

    /// A line of the live meeting was added or changed; the argument is its id ("" for the line still being said).
    event Action<string>? LineChanged;

    /// Imports an audio or video file, or a video link, as a new meeting and returns its id. `progress` goes from 0 to 1.
    Task<string> ImportMedia(string fileOrUrl, bool keepAudio, IProgress<double> progress, CancellationToken ct);

    /// Transcribes a file into a meeting that is not saved. `progress` goes from 0 to 1.
    Task<Session> Transcribe(string file, IProgress<double> progress, CancellationToken ct);

    /// Deletes meetings the way the app's own delete does (letting go of players, deleting recordings). A refusal or failure
    /// throws InvalidOperationException with an English message, which the tool prints.
    Task DeleteMeetings(IReadOnlyList<string> ids);

    /// Publishes meetings to Notion and Slack as set up in the app's settings; null where the app can't (the Mac app).
    Publishing.PublishService? Publisher => null;

    /// Asks the user whether an AI assistant may do `ask`, without taking the focus from what they are doing. Called on
    /// the UI thread; `ct` ends the wait (no answer in time, or the assistant went away) and the question goes with it.
    /// Unavailable where the app can't ask (the Mac app), which refuses the command.
    Task<AgentAnswer> AskUser(AgentAsk ask, CancellationToken ct) => Task.FromResult(AgentAnswer.Unavailable);
}
