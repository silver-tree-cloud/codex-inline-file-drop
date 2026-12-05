using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;

internal static class ComposerLocator
{
    private const int ObjIdClient = -4;
    private static readonly Guid AccessibleId = new Guid("618736E0-3C3D-11CF-810C-00AA00389B71");
    private static readonly Condition Edits = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit);
    private static readonly Condition Buttons = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button);

    // Query the accessibility tree without reading the text typed into the composer.
    public static Rectangle Locate(IntPtr window, Rectangle client, uint dpi, Rectangle previous)
    {
        try
        {
            PrimeRenderer(window);
            var root = AutomationElement.FromHandle(window);
            var candidates = new List<Rectangle>();
            Rectangle focused = Rectangle.Empty;
            foreach (AutomationElement edit in root.FindAll(TreeScope.Descendants, Edits))
            {
                AutomationElement.AutomationElementInformation info = edit.Current;
                if (info.IsOffscreen || !info.IsKeyboardFocusable ||
                    Array.IndexOf((info.ClassName ?? "").Split(' '), "ProseMirror") < 0)
                    continue;
                Rectangle editBounds = Bounds(info.BoundingRectangle);
                if (editBounds.Width < 100 || editBounds.Height < 14 || !client.Contains(editBounds) ||
                    editBounds.Bottom <= client.Top + client.Height / 2)
                    continue;

                var parent = TreeWalker.ControlViewWalker.GetParent(edit);
                if (parent == null || parent.Current.ControlType != ControlType.Group)
                    continue;
                var buttons = new List<Rectangle>();
                foreach (AutomationElement button in parent.FindAll(TreeScope.Children, Buttons))
                {
                    var buttonInfo = button.Current;
                    if (!buttonInfo.IsOffscreen)
                        buttons.Add(Bounds(buttonInfo.BoundingRectangle));
                }
                if (!HasComposerToolbar(editBounds, buttons, dpi))
                    continue;
                candidates.Add(editBounds);
                if (info.HasKeyboardFocus)
                    focused = editBounds;
            }

            if (!focused.IsEmpty)
                return focused;
            if (candidates.Count == 1)
                return candidates[0];
            return candidates.Contains(previous) ? previous : Rectangle.Empty;
        }
        catch (ElementNotAvailableException) { return Rectangle.Empty; }
        catch (COMException) { return Rectangle.Empty; }
        catch (InvalidOperationException) { return Rectangle.Empty; }
        catch (ArgumentException) { return Rectangle.Empty; }
    }

    internal static bool HasComposerToolbar(Rectangle edit, IEnumerable<Rectangle> buttons, uint dpi)
    {
        int unit = (int)Math.Max(1, dpi == 0 ? 96 : dpi);
        int nearEdge = 32 * unit / 96;
        int below = 70 * unit / 96;
        int sameRow = 18 * unit / 96;
        var left = new List<Rectangle>();
        var right = new List<Rectangle>();
        foreach (Rectangle button in buttons)
        {
            if (button.Width <= 0 || button.Height <= 0 ||
                button.Top < edit.Bottom - 3 || button.Top > edit.Bottom + below)
                continue;
            if (Math.Abs(button.Left - edit.Left) <= nearEdge)
                left.Add(button);
            if (Math.Abs(button.Right - edit.Right) <= nearEdge)
                right.Add(button);
        }
        foreach (Rectangle a in left)
            foreach (Rectangle b in right)
                if (a != b && Math.Abs(a.Top - b.Top) <= sameRow)
                    return true;
        return false;
    }

    private static Rectangle Bounds(System.Windows.Rect rect)
    {
        if (rect.IsEmpty)
            return Rectangle.Empty;
        return Rectangle.FromLTRB((int)Math.Ceiling(rect.Left), (int)Math.Ceiling(rect.Top),
            (int)Math.Floor(rect.Right), (int)Math.Floor(rect.Bottom));
    }

    private static void PrimeRenderer(IntPtr window)
    {
        // Chromium can expose only native window fragments before its AX provider is requested.
        EnumChildWindows(window, (child, unused) =>
        {
            var name = new StringBuilder(80);
            GetClassName(child, name, name.Capacity);
            if (name.ToString().StartsWith("Chrome_RenderWidgetHostHWND", StringComparison.Ordinal))
            {
                Guid iid = AccessibleId;
                object instance;
                if (AccessibleObjectFromWindow(child, ObjIdClient, ref iid, out instance) == 0 &&
                    instance != null && Marshal.IsComObject(instance))
                    Marshal.ReleaseComObject(instance);
            }
            return true;
        }, IntPtr.Zero);
    }

    private delegate bool VisitWindow(IntPtr handle, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr parent, VisitWindow callback, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder name, int length);

    [DllImport("oleacc.dll")]
    private static extern int AccessibleObjectFromWindow(IntPtr window, int objectId, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out object accessible);
}
