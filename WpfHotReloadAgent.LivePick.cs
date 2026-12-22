using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace WpfHotReload.Runtime;

// "Select element in the running program": while the IDE asks for it, the element under the pointer is outlined and a click of
// the left button picks it instead of reaching the program. The IDE learns the result, and says that it still wants one, with
// its poll of the live tree. Everything here runs on the application's dispatcher.
public static partial class WpfHotReloadAgent
{
    // Without a poll for this long the IDE is gone, or was detached: the program gets its clicks back
    private static readonly TimeSpan LivePickLease = TimeSpan.FromSeconds(5);

    private static bool _livePicking;
    private static bool _livePickHooked;
    private static bool _livePickSwallowRelease;
    private static DateTime _livePickPolled;
    private static DispatcherTimer? _livePickTimer;
    private static Cursor? _livePickCursor;
    private static string _livePickOutlineBefore = string.Empty;
    private static DependencyObject? _livePickHover;
    private static List<int>? _livePicked;

    /// <summary>Starts picking; the program's window comes to the front, where the user is about to click</summary>
    private static string LivePickStart()
    {
        if (!_livePicking)
        {
            _livePicking = true;
            _livePickOutlineBefore = _liveHighlightId;
            if (!_livePickHooked)
            {
                _livePickHooked = true;
                InputManager.Current.PreProcessInput += OnLivePickInput;
            }

            _livePickCursor = Mouse.OverrideCursor;
            Mouse.OverrideCursor = Cursors.Cross;
            if (_livePickTimer is null)
            {
                _livePickTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                _livePickTimer.Tick += (_, _) =>
                {
                    if (DateTime.UtcNow - _livePickPolled > LivePickLease)
                    {
                        EndLivePick(restoreOutline: true);
                    }
                };
            }

            _livePickTimer.Start();
            var windows = Application.Current.Windows.OfType<Window>()
                .Where(window => window is not HotReloadOverlayWindow && window.IsVisible && window.IsEnabled && window.WindowState != WindowState.Minimized)
                .ToList();
            if (windows.Count > 0 && !windows.Any(window => window.IsActive))
            {
                (windows.FirstOrDefault(window => window == Application.Current.MainWindow) ?? windows[0]).Activate();
            }
        }

        _livePicked = null;
        _livePickPolled = DateTime.UtcNow;
        return "{\"picking\":true}";
    }

    private static string LivePickCancel()
    {
        EndLivePick(restoreOutline: true);
        _livePicked = null;
        return "{\"picking\":false}";
    }

    private static void EndLivePick(bool restoreOutline)
    {
        if (!_livePicking)
        {
            return;
        }

        _livePicking = false;
        _livePickHover = null;
        _livePickTimer?.Stop();
        Mouse.OverrideCursor = _livePickCursor;
        _livePickCursor = null;
        if (!_livePickSwallowRelease)
        {
            UnhookLivePick();
        }

        if (restoreOutline)
        {
            LiveHighlight(LiveElementOrNull(_livePickOutlineBefore) is null ? null : _livePickOutlineBefore);
        }
    }

    private static void UnhookLivePick()
    {
        if (_livePickHooked)
        {
            _livePickHooked = false;
            InputManager.Current.PreProcessInput -= OnLivePickInput;
        }
    }

    /// <summary>
    /// The pick's part of a poll's answer: while it runs {"picking":true}, and after a click also "picked", the numbers from the
    /// root down to the element. A poll that does not say "picking" ends it: the IDE's user did, maybe while the program was paused.
    /// </summary>
    private static string LivePickState(string? query)
    {
        _livePickPolled = DateTime.UtcNow;
        if (query != "picking")
        {
            LivePickCancel();
            return string.Empty;
        }

        return ",\"picking\":" + (_livePicking ? "true" : "false")
            + (_livePicked is null ? string.Empty : ",\"picked\":[" + string.Join(",", _livePicked.Select(id => id.ToString(CultureInfo.InvariantCulture))) + "]");
    }

    private static void OnLivePickInput(object sender, PreProcessInputEventArgs e)
    {
        var input = e.StagingItem.Input;
        if (input is MouseButtonEventArgs { ChangedButton: MouseButton.Left } button)
        {
            if (_livePicking && button.RoutedEvent == Mouse.PreviewMouseDownEvent)
            {
                e.Cancel();
                _livePickSwallowRelease = true;
                PickLiveElement(LiveElementUnderPointer());
            }
            else if (!_livePicking && button.RoutedEvent == Mouse.PreviewMouseDownEvent)
            {
                // The release of the picking click never came here (it was outside the window): this click is the program's
                _livePickSwallowRelease = false;
                UnhookLivePick();
            }
            else if (_livePickSwallowRelease && button.RoutedEvent == Mouse.PreviewMouseUpEvent)
            {
                // A menu item, for one, acts on the release
                e.Cancel();
                _livePickSwallowRelease = false;
                if (!_livePicking)
                {
                    UnhookLivePick();
                }
            }
        }
        else if (_livePicking && input is KeyEventArgs { Key: Key.Escape } key && key.RoutedEvent == Keyboard.PreviewKeyDownEvent)
        {
            e.Cancel();
            EndLivePick(restoreOutline: true);
        }
        else if (_livePicking && input is MouseEventArgs move && move.RoutedEvent == Mouse.PreviewMouseMoveEvent)
        {
            HoverLiveElement(LiveElementUnderPointer());
        }
    }

    private static void HoverLiveElement(DependencyObject? element)
    {
        if (!ReferenceEquals(element, _livePickHover))
        {
            _livePickHover = element;
            LiveHighlight(element is null ? null : LiveId(element).ToString(CultureInfo.InvariantCulture));
        }
    }

    private static void PickLiveElement(DependencyObject? element)
    {
        if (element is null)
        {
            return;
        }

        HoverLiveElement(element);
        _livePicked = new List<int>();
        for (var at = element; at is not null; at = VisualTreeHelper.GetParent(at))
        {
            _livePicked.Insert(0, LiveId(at));
        }

        EndLivePick(restoreOutline: false);
    }

    private static DependencyObject? LiveElementUnderPointer()
    {
        if (Mouse.PrimaryDevice.ActiveSource?.RootVisual is not UIElement root)
        {
            return null;
        }

        return LiveElementAt(root, Mouse.PrimaryDevice.GetPosition(root));
    }

    /// <summary>
    /// What is drawn at a point of a root. An open menu captures the mouse, so its window reports the clicks in its popups too:
    /// the popups are asked first, the one opened last before the others.
    /// </summary>
    private static DependencyObject? LiveElementAt(UIElement root, Point point)
    {
        var screen = root.PointToScreen(point);
        foreach (var popup in LiveRoots().OfType<UIElement>().Where(other => other is not Window && !ReferenceEquals(other, root)).Reverse())
        {
            if (HitTestLive(popup, popup.PointFromScreen(screen)) is { } inPopup)
            {
                return inPopup;
            }
        }

        return HitTestLive(root, point);
    }

    private static DependencyObject? HitTestLive(UIElement root, Point point)
    {
        DependencyObject? hit = null;
        VisualTreeHelper.HitTest(
            root,
            candidate => candidate is LiveHighlightAdorner or UIElement { IsVisible: false } or UIElement { IsHitTestVisible: false }
                ? HitTestFilterBehavior.ContinueSkipSelfAndChildren
                : HitTestFilterBehavior.Continue,
            result =>
            {
                hit = result.VisualHit;
                return HitTestResultBehavior.Stop;
            },
            new PointHitTestParameters(point));
        return hit;
    }

    /// <summary>For tests: a click at a point ("x,y") of an element, from the hit test on</summary>
    private static string LivePickAt(string? id, string? at)
    {
        // No exception: a debugger would stop the program at it
        if (!_livePicking)
        {
            return "{\"picking\":false}";
        }

        var element = LiveElement(id) as UIElement ?? throw new ArgumentException("no UIElement " + id);
        var root = PresentationSource.FromVisual(element)?.RootVisual as UIElement ?? throw new ArgumentException("not shown: " + id);
        PickLiveElement(LiveElementAt(root, element.TranslatePoint(Point.Parse(at ?? string.Empty), root)));
        return "{\"picking\":" + (_livePicking ? "true" : "false") + "}";
    }
}
