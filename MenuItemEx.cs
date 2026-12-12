using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;

namespace ReelPlayer;

/// <summary>
/// A menu item that doesn't snatch focus from a sibling's open submenu while the mouse is on its way there.
/// WPF switches submenus as soon as the pointer crosses another row (instantly when Windows' menu delay is 0),
/// so moving diagonally from "Speed" to "1.5×" used to close the submenu just before the click.
/// Like Windows' own menus, rows crossed while heading towards the open submenu are ignored;
/// stopping on a row for a moment selects it as usual.
/// </summary>
public sealed class MenuItemEx : MenuItem
{
    static Point? _last, _previous; // the two most recent mouse positions, in screen pixels
    readonly DispatcherTimer _settle = new() { Interval = TimeSpan.FromMilliseconds(180) };
    bool _deferred;

    public MenuItemEx()
    {
        SetResourceReference(StyleProperty, typeof(MenuItem)); // keep the app's dark menu style
        _settle.Tick += (_, _) => ApplyDeferredEnter();
    }

    protected override void OnPreviewMouseMove(MouseEventArgs e)
    {
        var p = PointToScreen(e.GetPosition(this));
        if (_last is not Point last || (last - p).Length > 0.5)
        {
            _previous = _last;
            _last = p;
        }
        base.OnPreviewMouseMove(e);
    }

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        if (HeadingIntoSiblingSubmenu())
        {
            Defer();
            return; // don't highlight (and so don't close the sibling's submenu) yet
        }
        base.OnMouseEnter(e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_deferred && HeadingIntoSiblingSubmenu())
        {
            Defer(); // still on the way: restart the wait
            return;
        }
        if (_deferred)
        {
            ApplyDeferredEnter();
            return;
        }
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        _settle.Stop();
        _deferred = false;
        // Leaving this row on the way into this item's own open submenu: keep it open.
        if (IsSubmenuOpen && HeadingInto(this, this)) return;
        base.OnMouseLeave(e);
    }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (_deferred) ApplyDeferredEnter(); // a click means the user wants this row
        base.OnPreviewMouseLeftButtonDown(e);
    }

    void Defer()
    {
        _deferred = true;
        _settle.Stop();
        _settle.Start();
    }

    void ApplyDeferredEnter()
    {
        _settle.Stop();
        if (!_deferred) return;
        _deferred = false;
        if (IsMouseOver)
            base.OnMouseEnter(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = Mouse.MouseEnterEvent });
    }

    /// <summary>True when the pointer is moving from where it was towards a sibling's open submenu.</summary>
    bool HeadingIntoSiblingSubmenu()
    {
        if (ItemsControl.ItemsControlFromItemContainer(this) is not ItemsControl parent) return false;
        foreach (var item in parent.Items)
            if (item is MenuItem sibling && sibling != this && sibling.IsSubmenuOpen)
                return HeadingInto(sibling, this);
        return false;
    }

    /// <summary>True when the latest mouse movement points into <paramref name="owner"/>'s open submenu.</summary>
    static bool HeadingInto(MenuItem owner, MenuItem from)
    {
        // Where the pointer is now, and the last different place it was seen (enter/leave events arrive
        // before the new position is recorded, so compare against the live position).
        var p = from.PointToScreen(Mouse.GetPosition(from));
        Point q;
        if (_last is Point last && (last - p).Length > 0.5) q = last;
        else if (_previous is Point previous && (previous - p).Length > 0.5) q = previous;
        else return false;
        if (owner.Template?.FindName("PART_Popup", owner) is not Popup { Child: FrameworkElement child } || !child.IsVisible)
            return false;
        {
            var topLeft = child.PointToScreen(new Point(0, 0));
            var bottomRight = child.PointToScreen(new Point(child.ActualWidth, child.ActualHeight));
            // The edge of the submenu that faces the pointer (submenus usually open to the right; sometimes left).
            double edgeX = topLeft.X >= q.X ? topLeft.X : bottomRight.X;
            const double slack = 8; // forgive a slightly wobbly hand
            var a = new Point(edgeX, topLeft.Y - slack);
            var b = new Point(edgeX, bottomRight.Y + slack);
            return InTriangle(p, q, a, b);
        }
    }

    static bool InTriangle(Point p, Point a, Point b, Point c)
    {
        static double Cross(Point o, Point u, Point v) => (u.X - o.X) * (v.Y - o.Y) - (u.Y - o.Y) * (v.X - o.X);
        double d1 = Cross(p, a, b), d2 = Cross(p, b, c), d3 = Cross(p, c, a);
        bool negative = d1 < 0 || d2 < 0 || d3 < 0;
        bool positive = d1 > 0 || d2 > 0 || d3 > 0;
        return !(negative && positive);
    }
}
