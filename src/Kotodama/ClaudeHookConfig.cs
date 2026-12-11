using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kotodama;

/// <summary>Claude Codeのユーザー設定へKotodama Hooksを安全に統合します。</summary>
/// <remarks>Stop Hookは毎ターン追加応答を発生させるため登録しません。記録の促しはUserPromptSubmit HookとServer Instructionsに一本化します。</remarks>
internal static class ClaudeHookConfig
{
    private const string Marker = "--integration-id kotodama";

    internal static void Update(string path, string executablePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);

        var root = ReadRoot(path);
        var hooks = root["hooks"] as JsonObject ?? new JsonObject();
        root["hooks"] = hooks;
        AddHook(hooks, "UserPromptSubmit", BuildCommand(executablePath, "user-prompt-submit"));
        // 0.19.0以前が登録したStop Hookだけを削除し、利用者の他Hookは保持します。
        RemoveHook(hooks, "Stop");
        Write(path, root);
    }

    internal static void Remove(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path)) return;

        var root = ReadRoot(path);
        if (root["hooks"] is not JsonObject hooks) return;

        RemoveHook(hooks, "UserPromptSubmit");
        RemoveHook(hooks, "Stop");
        if (hooks.Count == 0) root.Remove("hooks");
        Write(path, root);
    }

    internal static string BuildCommand(string executablePath, string eventName) =>
        $"\"{executablePath}\" hook claude {eventName} {Marker}";

    private static JsonObject ReadRoot(string path)
    {
        if (!File.Exists(path)) return new JsonObject();
        return JsonNode.Parse(File.ReadAllText(path)) as JsonObject
            ?? throw new InvalidDataException("Claude settings root must be a JSON object.");
    }

    private static void AddHook(JsonObject hooks, string eventName, string command)
    {
        var matchers = hooks[eventName] as JsonArray ?? new JsonArray();
        hooks[eventName] = matchers;
        // インストール先が変わっても古い実行ファイルを指すHookを残さないよう、既存のKotodama Hookを置き換えます。
        if (RetargetKotodamaHooks(matchers, command)) return;

        matchers.Add(new JsonObject
        {
            ["hooks"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "command",
                    ["command"] = command,
                    ["timeout"] = 10,
                },
            },
        });
    }

    /// <summary>既存のKotodama Hookを1件だけ残してコマンドを置き換えます。1件でも残した場合はtrueを返します。</summary>
    private static bool RetargetKotodamaHooks(JsonArray matchers, string command)
    {
        var kept = false;
        foreach (var matcher in matchers.OfType<JsonObject>().ToArray())
        {
            if (matcher["hooks"] is not JsonArray commands) continue;
            foreach (var hook in commands.OfType<JsonObject>().Where(IsKotodamaHook).ToArray())
            {
                if (kept) commands.Remove(hook);
                else
                {
                    hook["command"] = command;
                    kept = true;
                }
            }

            if (commands.Count == 0) matchers.Remove(matcher);
        }

        return kept;
    }

    private static void RemoveHook(JsonObject hooks, string eventName)
    {
        if (hooks[eventName] is not JsonArray matchers) return;

        foreach (var matcher in matchers.OfType<JsonObject>().ToArray())
        {
            if (matcher["hooks"] is not JsonArray commands) continue;
            foreach (var command in commands.OfType<JsonObject>()
                         .Where(IsKotodamaHook)
                         .ToArray())
            {
                commands.Remove(command);
            }

            if (commands.Count == 0) matchers.Remove(matcher);
        }

        if (matchers.Count == 0) hooks.Remove(eventName);
    }

    private static bool IsKotodamaHook(JsonObject hook) =>
        hook["command"]?.GetValue<string>().Contains(Marker, StringComparison.Ordinal) == true;

    private static void Write(string path, JsonObject root)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        var tempPath = path + ".tmp";
        File.WriteAllText(tempPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine);
        File.Move(tempPath, path, true);
    }
}
