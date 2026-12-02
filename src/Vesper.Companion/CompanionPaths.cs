namespace Vesper.Companion;

/// <summary>
/// Where her files live: settings, the conversation log, typed lines from the settings page, job transcripts. One
/// folder, <c>~/.se2-vesper</c> (or <c>SE2_VESPER_HOME</c>), the one earlier versions used.
/// </summary>
/// <remarks>Not under AppData: earlier versions ran on Python, whose Microsoft Store build silently redirected writes
/// there into its own package folder, where nobody found the logs; the folder stayed.</remarks>
public sealed record CompanionPaths(string DataDir)
{
    /// <summary><c>SE2_VESPER_HOME</c>, else <c>~/.se2-vesper</c>.</summary>
    public static string DefaultDataDir()
    {
        var env = Environment.GetEnvironmentVariable("SE2_VESPER_HOME");
        return string.IsNullOrEmpty(env)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".se2-vesper")
            : env;
    }

    public static CompanionPaths Default() => new(DefaultDataDir());

    /// <summary>companion.json: the settings.</summary>
    public string ConfigFile => Path.Combine(DataDir, "companion.json");

    /// <summary>inbox.jsonl: lines typed elsewhere (the settings page, <c>vesper companion window</c>) for her, one JSON per line.</summary>
    public string InboxFile => Path.Combine(DataDir, "inbox.jsonl");

    /// <summary>companion.log.jsonl: the conversation and her system lines.</summary>
    public string LogFile => Path.Combine(DataDir, "companion.log.jsonl");

    /// <summary>companion.pid: the running companion (the launcher reads it too).</summary>
    public string PidFile => Path.Combine(DataDir, "companion.pid");

    /// <summary>jobs/: background job transcripts and the specs they write.</summary>
    public string JobsDir => Path.Combine(DataDir, "jobs");

    /// <summary>persona/: the Claude Code chat session's prompt, MCP config and stderr log.</summary>
    public string PersonaDir => Path.Combine(DataDir, "persona");

    /// <summary>last_utterance.wav: the last push-to-talk recording (to check the microphone with).</summary>
    public string LastUtterance => Path.Combine(DataDir, "last_utterance.wav");

    /// <summary>settings_page.json: her running settings page (<c>url</c>, <c>pid</c>), for <c>vesper companion
    /// window</c>; removed when she stops (<see cref="Settings.SettingsPageInfo"/>).</summary>
    public string SettingsPageFile => Path.Combine(DataDir, "settings_page.json");
}

/// <summary>Text files as Python's text mode writes them: "\n" becomes the platform's line end.</summary>
internal static class TextFiles
{
    public static string Platform(string text) =>
        Environment.NewLine == "\n" ? text : text.Replace("\n", Environment.NewLine);

    public static void Write(string path, string text) =>
        File.WriteAllText(path, Platform(text), new System.Text.UTF8Encoding(false));

    /// <summary>Reads as <c>encoding="utf-8-sig"</c> does (a BOM is skipped).</summary>
    public static string Read(string path) => File.ReadAllText(path, new System.Text.UTF8Encoding(false)).TrimStart('\uFEFF');
}
