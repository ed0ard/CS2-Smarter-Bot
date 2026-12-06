using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BotView;

internal sealed record Settings
{
    public bool Enabled { get; init; }
    public bool TravelEnabled { get; init; } = true;
    public bool CombatEnabled { get; init; } = true;
    public bool RecoilEnabled { get; init; } = true;
    [Range(0.25, 3)] public float TravelTimeScale { get; init; } = 1;
    [Range(0.25, 3)] public float CombatTimeScale { get; init; } = 1;
    [Range(100d, 2400)] public float MaxSpeed { get; init; } = 1065.7f;
    [Range(1000d, 80000)] public float MaxAcceleration { get; init; } = 20197.7f;
    [Range(0.015, 0.4)] public float TrackingSeconds { get; init; } = 0.109375f;
    [Range(1d, 90)] public float ReacquireDegrees { get; init; } = 10.77f;
    [Range(0d, 1)] public float TrackingLead { get; init; } = 0.75f;
    [Range(0d, 1)] public float RecoilBlend { get; init; } = 1;
    [Range(0, 1.5)] public float RecoilScale { get; init; } = 1;
    [Range(0.01, 0.4)] public float RecoilSettleSeconds { get; init; } = 0.025f;
    [Range(1d, 45)] public float MaxOverrideDegrees { get; init; } = 20;

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        NumberHandling = JsonNumberHandling.Strict,
        WriteIndented = true
    };

    internal static Settings Read(string file)
    {
        var settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(file), Json)
            ?? throw new InvalidDataException("Empty bot-view.json");
        Validator.ValidateObject(settings, new(settings), true);
        return settings;
    }

    internal Settings Change(string key, string value)
    {
        var property = typeof(Settings).GetProperty(key, BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase)
            ?? throw new ArgumentException($"Unknown setting {key}");
        var next = this with { };
        object parsed = property.PropertyType == typeof(bool)
            ? value.ToLowerInvariant() switch { "1" or "on" => true, "0" or "off" => false, _ => bool.Parse(value) }
            : float.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
        Validator.ValidateProperty(parsed, new(next) { MemberName = property.Name });
        property.SetValue(next, parsed);
        return next;
    }

    internal void Save(string path)
    {
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this, Json) + Environment.NewLine);
        File.Move(path + ".tmp", path, true);
    }
}
