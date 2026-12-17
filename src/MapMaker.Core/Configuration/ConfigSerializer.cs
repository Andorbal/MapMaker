using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MapMaker.Configuration;

public static class ConfigSerializer
{
    public const string DefaultFileName = "mapmaker.json";

    public static readonly JsonSerializerOptions Options = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DictionaryKeyPolicy = null,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
        return options;
    }

    public static MapMakerConfig Deserialize(string json)
    {
        var config = JsonSerializer.Deserialize<MapMakerConfig>(json, Options)
            ?? throw new MapMakerException("The configuration file is empty.");
        config.Mappers ??= [];
        foreach (var mapper in config.Mappers)
        {
            mapper.Maps ??= [];
        }
        return config;
    }

    public static string Serialize(MapMakerConfig config) =>
        JsonSerializer.Serialize(config, Options).ReplaceLineEndings("\n") + "\n";

    public static MapMakerConfig Load(string path)
    {
        try
        {
            return Deserialize(File.ReadAllText(path));
        }
        catch (JsonException ex)
        {
            throw new MapMakerException($"{path}: invalid configuration: {ex.Message}", ex);
        }
    }

    public static void Save(MapMakerConfig config, string path) => File.WriteAllText(path, Serialize(config));
}

/// <summary>An error the user can fix (bad configuration, missing type, ...). Reported without a stack trace.</summary>
public sealed class MapMakerException : Exception
{
    public MapMakerException(string message) : base(message) { }
    public MapMakerException(string message, Exception inner) : base(message, inner) { }
}
