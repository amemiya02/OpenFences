using OpenFences.Interop;

namespace OpenFences.App;

/// <summary>A context menu whose entries say what they do. Dark when apps are.</summary>
internal sealed class PopupMenu
{
    private sealed record Entry(string? Text, uint Flags, Action? Run, PopupMenu? Sub);

    private readonly List<Entry> _entries = [];

    /// <param name="keys">Shortcut to show at the right.</param>
    public PopupMenu Add(string text, Action run, bool enabled = true, bool check = false, string? keys = null)
    {
        _entries.Add(new Entry(Escape(text) + (keys is null ? "" : "\t" + keys), (enabled ? 0 : Native.MF_GRAYED) | (check ? Native.MF_CHECKED : 0), run, null));
        return this;
    }

    /// <summary>Text that can't be chosen.</summary>
    public PopupMenu Note(string text)
    {
        _entries.Add(new Entry(Escape(text), Native.MF_GRAYED, null, null));
        return this;
    }

    public PopupMenu Line()
    {
        if (_entries.Count > 0) _entries.Add(new Entry(null, Native.MF_SEPARATOR, null, null));
        return this;
    }

    public PopupMenu Add(string text, PopupMenu sub, bool check = false)
    {
        _entries.Add(new Entry(Escape(text), Native.MF_POPUP | (check ? Native.MF_CHECKED : 0), null, sub));
        return this;
    }

    private static string Escape(string text) => text.Replace("&", "&&");

    /// <summary>Shows the menu until the user has chosen. The menu is gone when the answer is there, so it may open a window.</summary>
    public Action? Choose(nint owner, POINT at)
    {
        var actions = new List<Action>();
        nint menu = Create(actions);
        try
        {
            int cmd = Native.TrackPopupMenuEx(menu, Native.TPM_RETURNCMD | Native.TPM_RIGHTBUTTON, at.X, at.Y, owner, 0);
            return cmd > 0 && cmd <= actions.Count ? actions[cmd - 1] : null;
        }
        finally { Native.DestroyMenu(menu); }
    }

    /// <summary>A menu destroys its submenus itself.</summary>
    private nint Create(List<Action> actions)
    {
        nint menu = Native.CreatePopupMenu();
        foreach (var e in _entries)
        {
            nuint id = 0;
            if (e.Sub is not null) id = (nuint)e.Sub.Create(actions);
            else if (e.Run is not null) { actions.Add(e.Run); id = (nuint)actions.Count; }
            Native.AppendMenuW(menu, e.Flags, id, e.Text);
        }
        return menu;
    }

    /// <summary>
    /// Makes this process's menus follow the app theme, as Explorer's do. Windows has no documented way;
    /// these two functions are the ones that Explorer uses, by number, since Windows 10 1903.
    /// </summary>
    public static unsafe void FollowTheme()
    {
        if (Environment.OSVersion.Version.Build < 18362 || !System.Runtime.InteropServices.NativeLibrary.TryLoad("uxtheme.dll", out nint module)) return;
        var setPreferredAppMode = (delegate* unmanaged<int, int>)Native.GetProcAddress(module, 135);
        var flushMenuThemes = (delegate* unmanaged<void>)Native.GetProcAddress(module, 136);
        if (setPreferredAppMode is null || flushMenuThemes is null) return;
        setPreferredAppMode(1 /*AllowDark*/);
        flushMenuThemes();
    }
}
