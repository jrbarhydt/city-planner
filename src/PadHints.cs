using Kiln;

namespace CityPlanner;

/// <summary>
/// Tracks whether the player last used a controller or keyboard/mouse so hints show native controller button glyphs
/// or keyboard key caps, and sets one-time controller defaults on key bindings.
/// </summary>
internal static class PadHints
{
    private static volatile bool _pad;
    private static long _padAt;
    private static KeyListener? _listener;

    public static bool Pad => _pad;

    public static void Start(Logger log)
    {
        try
        {
            _listener = KeyInput.Listen(p =>
            {
                if (!p.Down || p.Repeat) return false;
                var now = Environment.TickCount64;
                if (p.IsPad) _padAt = now;
                if (p.IsPad == _pad) return false;
                if (!p.IsPad && (p.Captured || now - _padAt < 500)) return false;
                _pad = p.IsPad;
                log.Info($"input: {(_pad ? "controller" : "keyboard and mouse")}");
                return false;
            }, KeyListenFlags.Pad | KeyListenFlags.Mouse);
            if (!_listener.Ok) log.Info($"input: keyboard keys only ({_listener.Reason})");
        }
        catch (Exception e)
        {
            log.Info($"input: keyboard keys only ({e.GetType().Name}: {e.Message})");
        }
    }

    /// <summary>Gives a binding its default controller button once (recorded in a marker file so later user edits stay).</summary>
    public static void GiveDefault(Logger log, string dataDir, KeyBinding? binding, string pad)
    {
        if (binding is null) return;
        try
        {
            var file = Path.Combine(dataDir, "pad-keys-given.txt");
            if (File.Exists(file) && File.ReadAllLines(file).Contains(binding.Id))
            {
                log.Info($"keys: {binding.Id}: {binding.KeyboardKey} and {binding.PadKey}");
                return;
            }
            if (binding.PadKey.IsNone)
            {
                var ok = KeyBindings.Rebind(binding.Id, pad);
                log.Info($"keys: {binding.Id}: controller button {pad} {(ok ? "given" : "refused")}; now {binding.KeyboardKey} and {binding.PadKey}");
            }
            Directory.CreateDirectory(dataDir);
            File.AppendAllLines(file, [binding.Id]);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.Info($"keys: {binding.Id}: no controller button ({e.GetType().Name}: {e.Message})");
        }
    }

    public static float DrawGlyph(UiDraw ui, float x, float midY, float height, UiPadButton button, bool draw = true)
    {
        if (UiGameLook.PadGlyph(UiPadFamily.Current, button) is not { State: UiArtState.Ready, Width: > 0, Height: > 0, Image: { } img } art)
            return 0;
        var width = height * art.Width / art.Height;
        if (draw)
        {
            var c = ui.Cursor;
            ui.SetCursor(x - c.WindowX, midY - height / 2 - c.WindowY);
            ui.Image(img, width, height);
        }
        return width;
    }

    public static float DrawGlyph(RenderFrameEvent e, float x, float midY, float height, UiPadButton button, bool draw = true)
    {
        if (UiGameLook.PadGlyph(UiPadFamily.Current, button) is not { State: UiArtState.Ready, Width: > 0, Height: > 0, Image: { } img } art)
            return 0;
        var width = height * art.Width / art.Height;
        if (draw) e.Draw.Image(img, x, midY - height / 2, x + width, midY + height / 2);
        return width;
    }
}
