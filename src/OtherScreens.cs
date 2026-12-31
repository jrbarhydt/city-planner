using System.Numerics;
using Kiln;

namespace CityPlanner;

/// <summary>Another Kiln screen can open over the planner, such as the creative menu (F7), and so can the Kiln menu. Then the
/// planner only shows: Kiln gives every open screen the mouse and the keys, also the ones underneath.</summary>
internal sealed partial class PlannerMode
{
    private volatile bool _behind;
    private int _behindFrames;        // since when, in frames
    private Vector2? _pointerSeen;    // the last place of the pointer while the planner was on top

    /// <summary>The pointer, while it is the planner's. What was being dragged is let go where it was.</summary>
    private Vector2? PointerOf(UiDraw ui) => !_behind ? ui.Pointer : _behindFrames == 1 ? _pointerSeen : null;

    private bool IsHeld(UiDraw ui, UiMouseButton button) => !_behind && ui.ButtonHeld(button);

    /// <summary>Looks for something over the planner, once a frame and before anything reads the mouse or the keys.</summary>
    private void LookForOtherScreens(UiDraw ui)
    {
        var screens = Ui.OpenScreens; // the top one is the last
        var top = _menu is { IsOpen: true } && screens.Count > 0 && screens[^1] != _menu ? screens[^1] : null;
        var behind = top is not null || ui.MenuOpen;
        // Read on every page. A page that doesn't use it would leave it to the map.
        var wheel = Interlocked.Exchange(ref _wheelNotches, 0);
        _wheel = behind ? 0 : wheel;
        if (behind != _behind) log.Info(behind ? $"planner menu: under {(top is null ? "the Kiln menu" : $"'{top.Title}'")}" : "planner menu: on top again");
        _behindFrames = behind ? _behindFrames + 1 : 0;
        if (!behind) _pointerSeen = ui.Pointer;
        if (_behind && !behind)
        {
            // The click that closed the other one isn't meant for the planner.
            _leftButtonWasDown = _rightButtonWasDown = _middleButtonWasDown = true;
            _pressedBefore = _rightBefore = true;
        }
        _behind = _g.Behind = behind;
        if (!behind) return;

        Interlocked.Exchange(ref _panKeys, 0);
        _escPressed = _backKeyPressed = _deleteKeyPressed = _buildKeyPressed = _arrowFocus = false;
        // Read all the same, so that a button still held afterwards isn't a new press.
        var panel = _padPanel;
        ReadPad(_menuPad, opening: true);
        _padPanel = panel;
        (_pad, _padPressed, _dpad, _step) = (default, default, default, default);
    }

    /// <summary>A click beside the other screen closes it. The click brings the planner to the front, and the other one would
    /// stay open behind it, out of sight.</summary>
    private void CloseOtherScreen(UiDraw ui)
    {
        if (!_behind || ui.MenuOpen || Ui.OpenScreens is not [.., var top] || top == _menu) return;
        _g.Place(0, 0);
        var clicked = ui.Selectable("##beside", false, ui.Width, Math.Max(1f, ui.Height - 24));
        if (clicked || ui.LastItem.Active) top.Close();
    }
}
