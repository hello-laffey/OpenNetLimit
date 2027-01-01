using System.Drawing;
using System.Runtime.InteropServices;
using Accessibility;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace OpenNetLimit.UI.Services;

/// <summary>Read the primary taskbar's available space. Never reparent or resize an Explorer window.</summary>
internal static class TaskbarLayout
{
    internal readonly record struct Slot(Rectangle Bounds, bool Light, bool Covered);

    // All rectangles are screen pixels. Stay inside the task list, not over toolbars or tray icons.
    internal static Rectangle? Place(Rectangle screen, Rectangle bar, Rectangle list, Rectangle tray, int dpi,
        Rectangle? foreground = null)
    {
        if (!screen.Contains(bar) || !bar.IntersectsWith(tray) || dpi <= 0 || foreground?.Contains(screen) == true)
            return null;
        int Pixels(int dip) => (int)Math.Round(dip * dpi / 96.0);
        var space = Rectangle.Intersect(bar, list);
        bool vertical = bar.Height > bar.Width;
        int gap = Pixels(3);
        int width = vertical ? Math.Min(space.Width - Pixels(2), Pixels(96)) : Pixels(96);
        int height = vertical ? Pixels(44) : Math.Min(space.Height, Pixels(40));
        if (width < Pixels(48) || height < Pixels(26)) return null;
        int x = space.Left + (space.Width - width) / 2;
        int y = space.Top + (space.Height - height) / 2;
        if (vertical)
            y = tray.Top >= space.Bottom ? space.Bottom - gap - height : space.Top + gap;
        else
            x = tray.Left >= space.Right ? space.Right - gap - width : space.Left + gap;
        var slot = new Rectangle(x, y, width, height);
        return space.Contains(slot) && !tray.IntersectsWith(slot) ? slot : null;
    }

    private static Rectangle? ForegroundBounds(nint bar, Rectangle screen)
    {
        var front = GetForegroundWindow();
        if (front == 0 || front == bar || front == GetShellWindow() || Bounds(front) is not { } rect || !rect.Contains(screen))
            return null;
        // The wallpaper can live in any of several WorkerW windows.
        var name = new System.Text.StringBuilder(64);
        GetClassName(front, name, name.Capacity);
        return name.ToString() is "WorkerW" or "Progman" ? null : rect;
    }

    // Run off the UI thread: MSAA can block while Explorer is busy. Read fresh handles after shell restarts.
    internal static Slot? FindSlot()
    {
        var bar = FindWindow("Shell_TrayWnd", null);
        if (bar == 0 || !IsWindowVisible(bar)) return null;
        var screen = Forms.Screen.FromHandle(bar).Bounds;
        var tray = Child(bar, "TrayNotifyWnd");
        var band = Child(Child(bar, "ReBarWindow32"), "MSTaskSwWClass");
        var list = Child(band, "MSTaskListWClass");
        if (Bounds(bar) is not { } taskbar || Bounds(tray) is not { } icons || Bounds(list) is not { } buttons
            || !IsWindowVisible(list)
            || Place(screen, taskbar, buttons, icons, (int)GetDpiForWindow(bar), ForegroundBounds(bar, screen)) is not { } slot
            || !IsFree(list, slot)) return null;

        var center = new Point(slot.Left + slot.Width / 2, slot.Top + slot.Height / 2);
        bool covered = GetAncestor(WindowFromPoint(center), 2 /* GA_ROOT */) == bar;
        return new Slot(slot, LightTaskbar(), covered);
    }

    private static bool IsFree(nint list, Rectangle slot)
    {
        // Task buttons are accessible children, not individual HWNDs. The list itself includes empty space.
        var iid = typeof(IAccessible).GUID;
        if (AccessibleObjectFromWindow(list, -4 /* OBJID_CLIENT */, ref iid, out var accessible) != 0 || accessible is null)
            return false;
        try
        {
            for (int child = accessible.accChildCount; child > 0; child--)
            {
                accessible.accLocation(out int x, out int y, out int w, out int h, child);
                if (w > 0 && h > 0 && slot.IntersectsWith(new Rectangle(x, y, w, h)))
                    return false;
            }
            return true;
        }
        catch (Exception e) when (e is COMException or ArgumentException or InvalidCastException)
        {
            // Buttons can disappear between the count and the bounds query. Wait for the next layout.
            return false;
        }
        finally { Marshal.ReleaseComObject(accessible); }
    }

    private static bool LightTaskbar()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("SystemUsesLightTheme") is 1 && key.GetValue("ColorPrevalence") is not 1;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or System.IO.IOException)
        {
            return false;
        }
    }

    private static nint Child(nint parent, string name) => parent == 0 ? 0 : FindWindowEx(parent, 0, name, null);
    private static Rectangle? Bounds(nint window) => window != 0 && GetWindowRect(window, out var r)
        ? Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom) : null;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindow(string className, string? title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowEx(nint parent, nint after, string className, string? title);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Rect rect);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint window, System.Text.StringBuilder name, int size);
    [DllImport("user32.dll")] private static extern nint GetShellWindow();
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags);
    [DllImport("oleacc.dll")]
    private static extern int AccessibleObjectFromWindow(nint window, int id, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IAccessible? accessible);
}
