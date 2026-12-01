using System.Text.Json;

namespace SE2Vesper.Link;

/// <summary>
/// Parts of Vesper Link that can be switched off while the game runs (<c>link.features</c>, <c>vesper perf off</c>), to
/// find out whether they cost the game frames: the holo tables (finding them, scanning, composing and drawing the
/// hologram) and Vesper's HUD panel. The link itself, missions in flight and requests stay on. The choice is kept in
/// <c>features.json</c> next to the log, so it holds across a restart of the game too.
/// </summary>
public sealed class LinkFeatures
{
    private volatile bool _holo = true, _hud = true;
    private readonly string? _path;

    public LinkFeatures(string? path = null)
    {
        _path = path;
        if (path is null || !File.Exists(path))
            return;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.TryGetProperty("holo", out var h) && h.ValueKind is JsonValueKind.False or JsonValueKind.True)
                _holo = h.GetBoolean();
            if (doc.RootElement.TryGetProperty("hud", out var u) && u.ValueKind is JsonValueKind.False or JsonValueKind.True)
                _hud = u.GetBoolean();
        }
        catch
        {
            // a broken file: everything on
        }
    }

    public bool Holo => _holo;
    public bool Hud => _hud;

    /// <summary>Changes the given switches (null leaves one as it is) and keeps them.</summary>
    public object Set(bool? holo, bool? hud)
    {
        if (holo is { } h)
            _holo = h;
        if (hud is { } u)
            _hud = u;
        if (_path is not null && (holo is not null || hud is not null))
        {
            try
            {
                File.WriteAllText(_path, JsonSerializer.Serialize(new { holo = _holo, hud = _hud }));
            }
            catch
            {
                // read-only folder: the switch still holds until the game closes
            }
        }
        return Snapshot();
    }

    public object Snapshot() => new { holo = _holo, hud = _hud };
}
