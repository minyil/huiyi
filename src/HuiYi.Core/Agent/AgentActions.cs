using System.Text.Json;
using System.Text.Json.Nodes;

namespace HuiYi.Agent;

/// What running an action means for the user's data.
public enum AgentEffect
{
    /// Only looks.
    Read,
    /// Changes something the user can change back.
    Write,
    /// Can't be undone, leaves the computer, or records: the app asks the user first (CliCommands.Agent.cs).
    Confirmed,
}

/// One thing an AI assistant can do in HuiYi, described once: its name, what it does, its arguments as a JSON Schema and
/// its effect. `huiyi mcp` offers the list as MCP tools. `Wire` is the app command behind it; null for what is read
/// straight from the data folder.
public sealed record AgentAction(string Name, string Title, string Description, AgentEffect Effect, string? Wire, JsonElement Schema)
{
    /// Every action. The texts are read by models, in English like the rest of the command line.
    public static IReadOnlyList<AgentAction> All { get; } =
    [
        Read("list_meetings", "List meetings", "Meetings, newest first: id, title, start, duration, group, whether there are notes. "
            + "Archived ones only with archived=true.", """
            "group":{"type":"string","description":"Group id or name"},
            "search":{"type":"string","description":"Only meetings containing this text"},
            "since":{"type":"string","description":"Only meetings from this day on, YYYY-MM-DD"},
            "archived":{"type":"boolean"},
            "limit":{"type":"integer","minimum":1,"description":"Default 20"}
            """),
        Read("get_meeting", "Meeting details", "One meeting: times, group, template, speakers, number of transcript lines, notes or not.",
            Id, "id"),
        Read("read_transcript", "Read transcript", "The transcript as `[time] speaker: text` lines, with the translation below when there is one. "
            + "Long ones come in parts: pass the offset the answer ends with to go on. id `live` reads the meeting being recorded.", Id + """
            ,"offset":{"type":"integer","minimum":0,"description":"First line, from 0"},
            "limit":{"type":"integer","minimum":1,"maximum":1000,"description":"Default 300"}
            """, "id"),
        Read("read_notes", "Read notes", "The meeting's notes (summary, topics, decisions, to-dos) as Markdown.", Id, "id"),
        Read("search_transcripts", "Search transcripts", "Transcript lines containing a text, across all meetings that aren't archived.", """
            "text":{"type":"string"},
            "limit":{"type":"integer","minimum":1,"description":"Default 30"}
            """, "text"),
        Read("list_todos", "List to-dos", "To-dos from meeting notes: meeting id, index in the meeting, text, owner, due date.", """
            "id":{"type":"string","description":"One meeting only (id, unique prefix, latest)"},
            "include_done":{"type":"boolean"}
            """),
        Read("list_groups", "List groups", "Meeting groups with their number of meetings.", ""),
        Read("list_templates", "List note templates", "The note templates that generate_notes can use.", ""),
        Make("get_status", "App status", "Whether HuiYi is running and recording, and the meeting being recorded.", AgentEffect.Read, "status", ""),

        Make("ask_meetings", "Ask about meetings", "Has HuiYi's own AI answer a question about one meeting or a whole group. "
            + "To reason about the content yourself, use read_notes and read_transcript.", AgentEffect.Read, "ask", """
            "question":{"type":"string"},
            "id":{"type":"string","description":"Meeting id, unique prefix, or latest. Give this or group"},
            "group":{"type":"string","description":"Group id or name"}
            """, "question"),
        Make("translate_text", "Translate", "Translates a text with the translator set up in HuiYi.", AgentEffect.Read, "translate", """
            "text":{"type":"string"},
            "to":{"type":"string","description":"Language code such as en, ja, zh-CN, zh-TW"},
            "from":{"type":"string"}
            """, "text", "to"),

        Make("rename_meeting", "Rename meeting", "Gives a meeting a new title.", AgentEffect.Write, "rename",
            Id + ""","title":{"type":"string"}""", "id", "title"),
        Make("move_meetings", "Move meetings to a group", "Puts meetings in a group, or takes them out of theirs with group `none`.",
            AgentEffect.Write, "move", Ids + ""","group":{"type":"string","description":"Group id or name, or none"}""", "ids", "group"),
        Make("archive_meetings", "Archive meetings", "Archives meetings. Nothing is deleted; restore_meetings brings them back.",
            AgentEffect.Write, "archive", Ids, "ids"),
        Make("restore_meetings", "Restore meetings", "Takes meetings out of the archive.", AgentEffect.Write, "restore", Ids, "ids"),
        Make("set_todo_done", "Tick a to-do", "Marks a to-do done or not done. The index comes from list_todos.", AgentEffect.Write, "todo",
            Id + ""","index":{"type":"integer","minimum":1},"done":{"type":"boolean"}""", "id", "index", "done"),
        Make("create_group", "Create group", "Makes a new, empty meeting group.", AgentEffect.Write, "group.create",
            """ "name":{"type":"string"}""", "name"),
        Make("rename_group", "Rename group", "Renames a meeting group.", AgentEffect.Write, "group.rename",
            """ "group":{"type":"string","description":"Group id or name"},"name":{"type":"string"}""", "group", "name"),
        Make("delete_group", "Delete group", "Deletes an empty group. One with meetings is refused: move them out first.",
            AgentEffect.Write, "group.delete", """ "group":{"type":"string","description":"Group id or name"}""", "group"),
        Make("import_media", "Import audio or video", "Transcribes an audio or video file, or a video link, into a new meeting. Can take minutes. "
            + "The user confirms links in HuiYi.",
            AgentEffect.Write, "import", """
            "file":{"type":"string","description":"Absolute path, or an http(s) link"},
            "title":{"type":"string"},
            "group":{"type":"string","description":"Group id or name"},
            "notes":{"type":"boolean","description":"Write notes too"},
            "keep_audio":{"type":"boolean"}
            """, "file"),
        Make("make_slides", "Make slides", "Has HuiYi's AI turn a meeting into a PowerPoint deck with speaker notes, written to a new file. "
            + "Can take a minute or more.", AgentEffect.Write, "slides", Id + """
            ,"path":{"type":"string","description":"Absolute path of the new .pptx; an existing file is refused"},
            "style":{"type":"string","enum":["review","decision","external"],"description":"external leaves out names and internal numbers"}
            """, "id", "path"),

        Make("generate_notes", "Generate notes", "Has HuiYi's AI write the meeting's notes and returns them. Can take a minute or more. "
            + "Replacing notes that exist needs the user's confirmation.", AgentEffect.Confirmed, "notes.generate",
            Id + ""","template":{"type":"string","description":"Template id or name from list_templates"}""", "id"),
        Make("start_recording", "Start recording", "Starts a meeting: HuiYi records what the computer plays and the microphone. "
            + "The user confirms in HuiYi.", AgentEffect.Confirmed, "start",
            """ "resume_id":{"type":"string","description":"Go on with this earlier meeting instead of a new one"}"""),
        Make("stop_recording", "Stop recording", "Ends the meeting being recorded. The user confirms in HuiYi.", AgentEffect.Confirmed, "stop", ""),
        Make("publish_meeting", "Publish to Notion or Slack", "Publishes a meeting's notes and to-dos to the Notion database and Slack channel "
            + "set up in HuiYi. The user confirms in HuiYi.", AgentEffect.Confirmed, "publish", Id + """
            ,"to":{"type":"string","enum":["notion","slack","all"],"description":"Default: the rule of the meeting's group"}
            """, "id"),
        Make("delete_meetings", "Delete meetings", "Deletes meetings and their recordings for good. The user confirms in HuiYi. "
            + "To only tidy up, use archive_meetings.", AgentEffect.Confirmed, "delete", Ids, "ids"),
    ];

    /// The actions as the `tools` of an OpenAI-compatible chat request, for the assistant inside the app.
    public static JsonArray AsChatTools() => new(All.Select(a => (JsonNode)new JsonObject
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = a.Name, ["description"] = a.Description, ["parameters"] = JsonNode.Parse(a.Schema.GetRawText()),
        },
    }).ToArray());

    /// The action with this name, or null.
    public static AgentAction? Find(string name) => All.FirstOrDefault(a => a.Name == name);

    private const string Id = """ "id":{"type":"string","description":"Meeting id, a unique prefix of it, latest, or live (being recorded)"}""";

    private const string Ids = """ "ids":{"type":"array","minItems":1,"items":{"type":"string"},"description":"Meeting ids"}""";

    private static AgentAction Read(string name, string title, string description, string properties, params string[] required) =>
        Make(name, title, description, AgentEffect.Read, null, properties, required);

    private static AgentAction Make(string name, string title, string description, AgentEffect effect, string? wire, string properties,
        params string[] required)
    {
        var need = required.Length == 0 ? "" : ",\"required\":" + JsonSerializer.Serialize(required);
        using var schema = JsonDocument.Parse("{\"type\":\"object\",\"properties\":{" + properties + "},\"additionalProperties\":false" + need + "}");
        return new AgentAction(name, title, description, effect, wire, schema.RootElement.Clone());
    }
}
