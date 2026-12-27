using System;
using System.IO;
using Godot;

/// <summary>
/// Optional assembly-reload probe for GDEditorBridge.
///
/// The engine prints assembly-load-context activity to stdout but never writes
/// a marker, so a caller cannot tell whether a build actually hot-reloaded.
/// This node is compiled into the host project's assembly, which means its
/// static <see cref="AlcId"/> is regenerated on every assembly load, and the
/// <see cref="ISerializationListener"/> callbacks fire around the unload.
///
/// It is instantiated and mounted by the GDScript plugin entry point
/// (plugin.gd), so it does not register itself as an editor plugin and needs no
/// extra entry in Project Settings &gt; Plugins. Projects without C# simply never
/// load this file.
///
/// The written payload is:
///   {"producer":"gd-editor-bridge","alc":"&lt;8 hex&gt;","phase":"&lt;phase&gt;","unix_ms":&lt;ms&gt;}
/// with phase one of: loading, loaded, unloading, unloaded, deserialized,
/// load-failed. It is mirrored to res://.godot/ (project-local, always
/// git-ignored) and to user:// (survives a project move).
///
/// The class name must stay identical to the file name for Godot to bind it.
/// </summary>
[Tool]
public partial class GdEditorBridgeAlcProbe : Node, ISerializationListener
{
    private const string MirrorPath = "res://.godot/gd-editor-bridge-alc.json";
    private const string UserPath = "user://gd-editor-bridge-alc.json";
    private const string Producer = "gd-editor-bridge";

    /// <summary>Fresh on every assembly load, so a changed id means a real reload.</summary>
    public static readonly string AlcId = Guid.NewGuid().ToString("N")[..8];

    private static bool _announcedLoad;

    public override void _Ready()
    {
        if (!_announcedLoad)
        {
            _announcedLoad = true;
            Emit("loading");
        }

        Emit("loaded");
    }

    /// <summary>Called by the .NET runtime immediately before the ALC is unloaded.</summary>
    public void OnBeforeSerialize()
    {
        Emit("unloading");
    }

    /// <summary>Called when this instance is restored after an assembly reload.</summary>
    public void OnAfterDeserialize()
    {
        Emit("deserialized");
    }

    private static void Emit(string phase)
    {
        long unixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string payload =
            $"{{\"producer\":\"{Producer}\",\"alc\":\"{AlcId}\",\"phase\":\"{phase}\",\"unix_ms\":{unixMs}}}";
        Write(UserPath, payload);
        Write(MirrorPath, payload);
    }

    private static void Write(string resourcePath, string payload)
    {
        try
        {
            string absolute = ProjectSettings.GlobalizePath(resourcePath);
            string? directory = Path.GetDirectoryName(absolute);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllText(absolute, payload);
        }
        catch (Exception exception)
        {
            GD.PrintErr($"[GDEditorBridge] ALC probe could not write {resourcePath}: {exception.Message}");
        }
    }
}
