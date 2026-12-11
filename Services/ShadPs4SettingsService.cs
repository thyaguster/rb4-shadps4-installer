using System.Text.Json;
using System.Text.Json.Nodes;

namespace RB4ShadPS4Installer.Services;

internal sealed record ShadPs4Settings(
    bool ConfigExists,
    string FullScreenMode,
    int WindowWidth,
    int WindowHeight,
    string PresentMode,
    int VblankFrequency,
    bool FsrEnabled,
    bool ShowFpsCounter,
    int VolumeSlider,
    int AudioBackend,
    bool NeoMode,
    bool PipelineCacheEnabled,
    bool DiscordRpcEnabled,
    bool BackgroundControllerInput,
    int CursorState,
    int MidiDrumsMinVelocity,
    int MidiDrumsPulseMs)
{
    public static ShadPs4Settings Defaults(bool configExists = false) => new(
        ConfigExists: configExists,
        FullScreenMode: "Windowed",
        WindowWidth: 1280,
        WindowHeight: 720,
        PresentMode: "Mailbox",
        VblankFrequency: 60,
        FsrEnabled: false,
        ShowFpsCounter: false,
        VolumeSlider: 100,
        AudioBackend: 0,
        NeoMode: false,
        PipelineCacheEnabled: false,
        DiscordRpcEnabled: false,
        BackgroundControllerInput: false,
        CursorState: 1,
        MidiDrumsMinVelocity: 10,
        MidiDrumsPulseMs: 30);

    public static ShadPs4Settings Rb4Recommended(ShadPs4Settings current) => current with
    {
        FullScreenMode = "Fullscreen (Windowed)",
        PresentMode = "Mailbox",
        VblankFrequency = 60,
        VolumeSlider = 100,
        NeoMode = false,
        PipelineCacheEnabled = true,
        BackgroundControllerInput = true,
        CursorState = 1
    };
}

internal static class ShadPs4SettingsService
{
    public static ShadPs4Settings Load(string userDirectory)
    {
        var configPath = Path.Combine(userDirectory, "config.json");
        if (!File.Exists(configPath))
            return ShadPs4Settings.Defaults(configExists: false);

        try
        {
            var root = JsonNode.Parse(File.ReadAllText(configPath))?.AsObject();
            if (root is null) return ShadPs4Settings.Defaults(configExists: false);

            var general = root["General"] as JsonObject;
            var gpu = root["GPU"] as JsonObject;
            var audio = root["Audio"] as JsonObject;
            var input = root["Input"] as JsonObject;
            var vulkan = root["Vulkan"] as JsonObject;

            var fullScreen = GetBool(gpu, "full_screen", false);
            var fullScreenMode = GetString(gpu, "full_screen_mode", fullScreen ? "Fullscreen (Windowed)" : "Windowed");

            return new ShadPs4Settings(
                ConfigExists: true,
                FullScreenMode: fullScreenMode,
                WindowWidth: GetInt(gpu, "window_width", 1280),
                WindowHeight: GetInt(gpu, "window_height", 720),
                PresentMode: GetString(gpu, "present_mode", "Mailbox"),
                VblankFrequency: GetInt(gpu, "vblank_frequency", 60),
                FsrEnabled: GetBool(gpu, "fsr_enabled", false),
                ShowFpsCounter: GetBool(general, "show_fps_counter", false),
                VolumeSlider: Math.Clamp(GetInt(general, "volume_slider", 100), 0, 100),
                AudioBackend: GetInt(audio, "audio_backend", 0),
                NeoMode: GetBool(general, "neo_mode", false),
                PipelineCacheEnabled: GetBool(vulkan, "pipeline_cache_enabled", false),
                DiscordRpcEnabled: GetBool(general, "discord_rpc_enabled", false),
                BackgroundControllerInput: GetBool(input, "background_controller_input", false),
                CursorState: Math.Clamp(GetInt(input, "cursor_state", 1), 0, 2),
                MidiDrumsMinVelocity: Math.Clamp(GetInt(input, "midi_drums_min_velocity", 10), 0, 127),
                MidiDrumsPulseMs: Math.Clamp(GetInt(input, "midi_drums_pulse_ms", 30), 5, 100));
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return ShadPs4Settings.Defaults(configExists: false);
        }
    }

    public static void Save(string userDirectory, ShadPs4Settings settings)
    {
        Directory.CreateDirectory(userDirectory);
        var configPath = Path.Combine(userDirectory, "config.json");

        JsonObject root;
        if (File.Exists(configPath))
        {
            root = JsonNode.Parse(File.ReadAllText(configPath))?.AsObject()
                ?? new JsonObject();
        }
        else
        {
            root = new JsonObject();
        }

        var general = EnsureSection(root, "General");
        var gpu = EnsureSection(root, "GPU");
        var audio = EnsureSection(root, "Audio");
        var input = EnsureSection(root, "Input");
        var vulkan = EnsureSection(root, "Vulkan");

        var isFullscreen = !string.Equals(settings.FullScreenMode, "Windowed", StringComparison.OrdinalIgnoreCase);
        gpu["full_screen"] = isFullscreen;
        gpu["full_screen_mode"] = settings.FullScreenMode;
        gpu["window_width"] = settings.WindowWidth;
        gpu["window_height"] = settings.WindowHeight;
        gpu["present_mode"] = settings.PresentMode;
        gpu["vblank_frequency"] = settings.VblankFrequency;
        gpu["fsr_enabled"] = settings.FsrEnabled;

        general["show_fps_counter"] = settings.ShowFpsCounter;
        general["volume_slider"] = Math.Clamp(settings.VolumeSlider, 0, 100);
        general["neo_mode"] = settings.NeoMode;
        general["discord_rpc_enabled"] = settings.DiscordRpcEnabled;

        audio["audio_backend"] = settings.AudioBackend;

        vulkan["pipeline_cache_enabled"] = settings.PipelineCacheEnabled;

        input["background_controller_input"] = settings.BackgroundControllerInput;
        input["cursor_state"] = Math.Clamp(settings.CursorState, 0, 2);
        input["midi_drums_min_velocity"] = Math.Clamp(settings.MidiDrumsMinVelocity, 0, 127);
        input["midi_drums_pulse_ms"] = Math.Clamp(settings.MidiDrumsPulseMs, 5, 100);

        var temporary = configPath + ".rb4-installer.tmp";
        File.WriteAllText(temporary, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temporary, configPath, overwrite: true);
    }

    private static JsonObject EnsureSection(JsonObject root, string name)
    {
        if (root[name] is JsonObject existing)
            return existing;
        var created = new JsonObject();
        root[name] = created;
        return created;
    }

    private static bool GetBool(JsonObject? obj, string key, bool fallback) =>
        obj is not null && obj.TryGetPropertyValue(key, out var node) && node is JsonValue val && val.TryGetValue<bool>(out var result)
            ? result
            : fallback;

    private static int GetInt(JsonObject? obj, string key, int fallback) =>
        obj is not null && obj.TryGetPropertyValue(key, out var node) && node is JsonValue val && val.TryGetValue<int>(out var result)
            ? result
            : fallback;

    private static string GetString(JsonObject? obj, string key, string fallback) =>
        obj is not null && obj.TryGetPropertyValue(key, out var node) && node is JsonValue val && val.TryGetValue<string>(out var result) && !string.IsNullOrWhiteSpace(result)
            ? result
            : fallback;
}
