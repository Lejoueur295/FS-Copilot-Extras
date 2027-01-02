namespace FsCopilot.Simulation;

using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

internal static class LocalStateStorage
{
    private static readonly string BaseDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FsCopilot-A320");

    public static T Load<T>(string fileName, T fallback, JsonTypeInfo<T> type)
    {
        try
        {
            var path = GetPath(fileName);
            // First start: take over the sidestick setup of the normal FS Copilot, without ever changing its file.
            if (!File.Exists(path))
                path = Path.Combine(Path.GetDirectoryName(BaseDirectory)!, "FsCopilot", fileName);
            if (!File.Exists(path))
                return fallback;

            var json = File.ReadAllText(path);
            var value = JsonSerializer.Deserialize(json, type);
            return value ?? fallback;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[Settings] Failed to load {FileName}", fileName);
            return fallback;
        }
    }

    public static void Save<T>(string fileName, T value, JsonTypeInfo<T> type)
    {
        try
        {
            Directory.CreateDirectory(BaseDirectory);
            var path = GetPath(fileName);
            var json = JsonSerializer.Serialize(value, type);
            // Next to it first: a crash while writing must not cost the settings.
            File.WriteAllText(path + ".tmp", json);
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[Settings] Failed to save {FileName}", fileName);
        }
    }

    private static string GetPath(string fileName) => Path.Combine(BaseDirectory, fileName);
}

// Source-generated, so that trimming the published app can't remove what these need.
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(FenixSyncHelper.Saved))]
[JsonSerializable(typeof(FenixSidestickProfileState.PersistedSettings))]
internal partial class FenixStorage : JsonSerializerContext;
