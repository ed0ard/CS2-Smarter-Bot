using System.Text.Json;

namespace BotState;

internal sealed record Preset(string Name, string ProfilePath, float FlashScale, float HurtRevealSec);

internal static class Presets
{
    public static Preset Load(string directory, string name)
    {
        using var stream = File.OpenRead(Path.Combine(directory, "presets.json"));
        using var json = JsonDocument.Parse(stream, new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowDuplicateProperties = false
        });
        if (json.RootElement.ValueKind != JsonValueKind.Object)
            throw new FormatException("presets.json: expected a preset map.");

        var entries = new Dictionary<string, JsonProperty>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in json.RootElement.EnumerateObject())
            if (!entries.TryAdd(entry.Name, entry))
                throw new FormatException($"Duplicate preset: {entry.Name}");
        if (!entries.TryGetValue(name, out var preset))
            throw new FormatException($"Available: {string.Join(", ", entries.Keys)}");

        var fields = preset.Value;
        string? profile = fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty("profile", out var file)
            && file.ValueKind == JsonValueKind.String ? file.GetString() : null;
        if (string.IsNullOrWhiteSpace(profile))
            throw new FormatException("Expected a profile path.");
        string path;
        try { path = Path.GetFullPath(profile, directory); }
        catch (ArgumentException ex) { throw new FormatException("Invalid profile path.", ex); }
        return new Preset(preset.Name, path, Number("flashScale"), Number("hurtRevealSec"));

        float Number(string key)
        {
            if (!fields.TryGetProperty(key, out var field) || field.ValueKind != JsonValueKind.Number
                || !field.TryGetSingle(out float value) || !float.IsFinite(value) || value < 0)
                throw new FormatException($"Expected a nonnegative number for {key}.");
            return value;
        }
    }
}
