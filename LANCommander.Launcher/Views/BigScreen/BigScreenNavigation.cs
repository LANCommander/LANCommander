using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using LANCommander.Launcher.Controls;

namespace LANCommander.Launcher.Views.BigScreen;

/// <summary>
/// Where the D-pad goes in big screen mode. Avalonia's directional focus picks the nearest control by
/// distance alone, which on a TV reads as random: Down from a description lands in the next column
/// because something there is a little closer, Left from deep in a settings page lands on whichever
/// section is level with it. This moves the way a console's shell does:
/// <list type="bullet">
/// <item>Up and Down go to the next line in the same column first (anything overlapping the focused
/// control's width), and keep the column they started in across a run of presses, so passing a
/// narrow control doesn't drift sideways.</item>
/// <item>Left and Right stay on the same line first.</item>
/// <item>A carousel (<c>ItemsControl.BsCarousel</c>) stops at its ends, and coming back to it from
/// above or below returns to the item it was left on.</item>
/// <item>A group (any control with the <c>BsNavGroup</c> class: a settings rail, a settings page)
/// keeps Up and Down inside itself, is returned to where it was left when entered from the side, and
/// with <c>BsNavEntryFirst</c> enters at its first control when it has no memory.</item>
/// </list>
/// </summary>
internal static class BigScreenNavigation
{
    public const string CarouselClass = "BsCarousel";
    public const string GroupClass = "BsNavGroup";
    public const string EntryFirstClass = "BsNavEntryFirst";

    /// <summary>A control that uses Left and Right itself, as a slider does: the on-screen keyboard's caret.</summary>
    public const string OwnsLeftRightClass = "BsOwnsLeftRight";

    // Controls a hair inside the line still count as past it (rounding, a ring's margin)
    private const double Slop = 6;

    private static readonly ConditionalWeakTable<Control, WeakReference<InputElement>> Remembered = new();

    // The column a run of Up/Down presses started in, and the control it last landed on
    private static double? _anchorX;
    private static WeakReference<InputElement>? _anchorFor;

    /// <summary>Records <paramref name="focused"/> as where each carousel and group around it was left.</summary>
    public static void Remember(InputElement focused)
    {
        foreach (var container in ((Visual)focused).GetVisualAncestors().OfType<Control>())
        {
            if (IsCarousel(container) || IsGroup(container))
                Remembered.AddOrUpdate(container, new WeakReference<InputElement>(focused));
        }
    }

    /// <summary>Forgets where <paramref name="group"/> was left (its content changed: a new settings section).</summary>
    public static void Forget(Control group) => Remembered.Remove(group);

    /// <summary>
    /// Moves focus from <paramref name="current"/> in <paramref name="direction"/> among the controls
    /// under <paramref name="scope"/>. Returns false when this doesn't apply and the press should go to
    /// the control (a slider's Left and Right); true otherwise, moved or at an edge.
    /// </summary>
    public static bool Move(Visual scope, InputElement current, NavigationDirection direction)
    {
        var vertical = direction is NavigationDirection.Up or NavigationDirection.Down;

        // A slider is changed with Left and Right; a grid that pages through a virtualized list moves itself
        if (!vertical && (current is Slider || current is Control { Classes: var classes } && classes.Contains(OwnsLeftRightClass)))
            return false;

        if (((Visual)current).GetSelfAndVisualAncestors().OfType<ItemsRepeater>().Any(DirectionalNavigation.GetIsEnabled))
            return false;

        if (Bounds(current, scope) is not { } from)
            return false;

        var currentVisual = (Visual)current;

        // The column only carries over from a press that landed here
        if (_anchorFor == null || !_anchorFor.TryGetTarget(out var landed) || !ReferenceEquals(landed, current))
            _anchorX = null;

        // Along a carousel: the next item, or stay at its end
        if (!vertical && CarouselOf(currentVisual) is { } carousel)
        {
            var next = NextInCarousel(carousel, currentVisual, direction == NavigationDirection.Right);

            if (next != null)
                Land(next, vertical: false, from);

            return true;
        }

        var group = GroupOf(currentVisual);
        var candidates = Candidates(scope, current).ToList();

        Candidate? pick = null;

        if (group != null)
        {
            var inGroup = candidates.Where(c => group.IsVisualAncestorOf(c.Visual)).ToList();

            pick = Choose(inGroup, from, direction);

            // Up and Down stay in the group; to the side, out of it when there's nothing more in it
            if (pick == null && vertical)
                return true;

            if (pick == null)
                pick = Choose(candidates.Where(c => !group.IsVisualAncestorOf(c.Visual)).ToList(), from, direction);
        }
        else
        {
            pick = Choose(candidates, from, direction);
        }

        if (pick == null)
            return true;

        Land(Enter(pick.Value, currentVisual, scope), vertical, from);
        return true;
    }

    private static void Land(InputElement target, bool vertical, Rect from)
    {
        // A run of Up/Down keeps the column it started in; anything else starts afresh
        _anchorX = vertical ? _anchorX ?? from.Center.X : null;
        _anchorFor = new WeakReference<InputElement>(target);

        target.Focus(NavigationMethod.Directional);
    }

    /// <summary>Entering a carousel or a group from outside it: where it was left, else its first control, else the pick.</summary>
    private static InputElement Enter(Candidate pick, Visual current, Visual scope)
    {
        foreach (var container in pick.Visual.GetVisualAncestors().OfType<Control>())
        {
            if (ReferenceEquals(container, scope))
                break;

            if (!IsCarousel(container) && !IsGroup(container))
                continue;

            if (container.IsVisualAncestorOf(current))
                continue;

            if (Remembered.TryGetValue(container, out var reference) && reference.TryGetTarget(out var remembered)
                && remembered is Visual { IsEffectivelyVisible: true } visual && container.IsVisualAncestorOf(visual)
                && remembered.IsEffectivelyEnabled && remembered.Focusable)
                return remembered;

            if (IsGroup(container) && container.Classes.Contains(EntryFirstClass))
            {
                var first = Candidates(container, null)
                    .OrderBy(c => c.Rect.Top).ThenBy(c => c.Rect.Left)
                    .FirstOrDefault();

                if (first.Element != null)
                    return first.Element;
            }
        }

        return pick.Element;
    }

    // ── Choosing ──────────────────────────────────────────────────────────────────────────────────

    private readonly record struct Candidate(InputElement Element, Visual Visual, Rect Rect);

    private static Candidate? Choose(IReadOnlyList<Candidate> candidates, Rect from, NavigationDirection direction)
    {
        switch (direction)
        {
            case NavigationDirection.Down:
            case NavigationDirection.Up:
            {
                var down = direction == NavigationDirection.Down;
                var ahead = candidates.Where(c => down ? c.Rect.Top >= from.Bottom - Slop : c.Rect.Bottom <= from.Top + Slop).ToList();

                if (ahead.Count == 0)
                    return null;

                var anchor = _anchorX ?? from.Center.X;

                // The same column first: anything overlapping the control's width, or the column the run started in
                var column = ahead.Where(c => Overlap(c.Rect.Left, c.Rect.Right, from.Left, from.Right) > 0 || c.Rect.Left <= anchor && anchor <= c.Rect.Right).ToList();
                var pool = column.Count > 0 ? column : ahead;

                // The nearest line, then the control on it nearest the column
                var nearest = down ? pool.MinBy(c => c.Rect.Top) : pool.MaxBy(c => c.Rect.Bottom);
                var line = pool.Where(c => Overlap(c.Rect.Top, c.Rect.Bottom, nearest.Rect.Top, nearest.Rect.Bottom) > 0).ToList();

                return line
                    .OrderBy(c => Gap(anchor, c.Rect.Left, c.Rect.Right))
                    .ThenBy(c => Math.Abs(c.Rect.Center.X - anchor))
                    .First();
            }

            default:
            {
                var right = direction == NavigationDirection.Right;
                var ahead = candidates.Where(c => right ? c.Rect.Left >= from.Right - Slop : c.Rect.Right <= from.Left + Slop).ToList();

                if (ahead.Count == 0)
                    return null;

                // The same line first: anything overlapping the control's height
                var sameLine = ahead.Where(c => Overlap(c.Rect.Top, c.Rect.Bottom, from.Top, from.Bottom) > Math.Min(c.Rect.Height, from.Height) * 0.25).ToList();

                if (sameLine.Count > 0)
                    return sameLine.MinBy(c => right ? c.Rect.Left - from.Right : from.Left - c.Rect.Right);

                // Otherwise the nearest, with height costing more than width
                return ahead.MinBy(c =>
                    (right ? c.Rect.Left - from.Right : from.Left - c.Rect.Right)
                    + 3 * Gap(from.Center.Y, c.Rect.Top, c.Rect.Bottom));
            }
        }
    }

    private static double Overlap(double aStart, double aEnd, double bStart, double bEnd) =>
        Math.Min(aEnd, bEnd) - Math.Max(aStart, bStart);

    private static double Gap(double point, double start, double end) =>
        point < start ? start - point : point > end ? point - end : 0;

    // ── The controls ──────────────────────────────────────────────────────────────────────────────

    private static IEnumerable<Candidate> Candidates(Visual scope, InputElement? except)
    {
        foreach (var visual in scope.GetVisualDescendants())
        {
            if (visual is not InputElement element || ReferenceEquals(element, except))
                continue;

            if (!element.Focusable || !element.IsEffectivelyVisible || !element.IsEffectivelyEnabled)
                continue;

            if (element is ScrollViewer or ItemsControl or TopLevel)
                continue;

            if (Bounds(element, scope) is { } rect)
                yield return new Candidate(element, visual, rect);
        }
    }

    private static Rect? Bounds(InputElement element, Visual scope)
    {
        var visual = (Visual)element;

        if (visual.Bounds.Width <= 0 || visual.Bounds.Height <= 0)
            return null;

        return visual.TransformToVisual(scope) is { } transform
            ? new Rect(visual.Bounds.Size).TransformToAABB(transform)
            : null;
    }

    private static bool IsCarousel(Control control) => control is ItemsControl && control.Classes.Contains(CarouselClass);

    private static bool IsGroup(Control control) => control.Classes.Contains(GroupClass);

    private static ItemsControl? CarouselOf(Visual visual) =>
        visual.GetVisualAncestors().OfType<ItemsControl>().FirstOrDefault(c => c.Classes.Contains(CarouselClass));

    private static Control? GroupOf(Visual visual) =>
        visual.GetVisualAncestors().OfType<Control>().FirstOrDefault(IsGroup);

    /// <summary>The first focusable control in the item after (or before) the one holding <paramref name="current"/>.</summary>
    private static InputElement? NextInCarousel(ItemsControl carousel, Visual current, bool forward)
    {
        if (carousel.ItemsPanelRoot is not { } panel)
            return null;

        var items = panel.Children.Where(c => c.IsVisible).ToList();
        var index = items.FindIndex(c => ReferenceEquals(c, current) || c.IsVisualAncestorOf(current));

        if (index < 0)
            return null;

        for (var i = index + (forward ? 1 : -1); i >= 0 && i < items.Count; i += forward ? 1 : -1)
        {
            var target = items[i].GetSelfAndVisualDescendants()
                .OfType<InputElement>()
                .FirstOrDefault(e => e.Focusable && e.IsEffectivelyVisible && e.IsEffectivelyEnabled && e is not ScrollViewer and not ItemsControl);

            if (target != null)
                return target;
        }

        return null;
    }
}
