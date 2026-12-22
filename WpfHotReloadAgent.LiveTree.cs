using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;

namespace WpfHotReload.Runtime;

// The live visual tree and its property explorer: what the IDE's Live Visual Tree and Live Property Explorer windows
// show of the running application. Every request runs on the application's dispatcher, and answers in JSON written
// here by hand, so the .NET Framework agent (which has no System.Text.Json) answers the same.
public static partial class WpfHotReloadAgent
{
    // An element keeps its ID for as long as it lives, so the IDE can refresh the tree and keep its selection
    private static readonly ConditionalWeakTable<DependencyObject, object> _liveIds = new();
    private static readonly Dictionary<int, WeakReference<DependencyObject>> _liveElements = new();
    private static int _nextLiveId;
    private static Adorner? _liveHighlight;
    private static string _liveHighlightId = string.Empty;

    // What the IDE polls to know that the tree has to be read again
    private static UIElement? _liveLayoutProbe;
    private static bool _liveTreeDirty = true;
    private static long _liveRootsHash;
    private static long _liveTreeHash;
    private static int _liveTreeVersion;

    // A runaway tree (a virtualizing list turned off over thousands of items) still answers
    private const int LiveTreeNodeLimit = 20000;

    private static string LiveTreeCore(PipeRequest request) => request.Action switch
    {
        "tree" => LiveTree(),
        "poll" => LivePoll(request.Query),
        "pickStart" => LivePickStart(),
        "pickCancel" => LivePickCancel(),
        "pickAt" => LivePickAt(request.Query, request.Value),
        "properties" => LiveProperties(request.Query),
        "setProperty" => LiveSetProperty(request.Query, request.Property, request.Value),
        "highlight" => LiveHighlight(request.Query),
        _ => throw new ArgumentException("unknown live tree action: " + request.Action),
    };

    private static int LiveId(DependencyObject element)
    {
        var id = (int)_liveIds.GetValue(element, key =>
        {
            var next = ++_nextLiveId;
            _liveElements[next] = new WeakReference<DependencyObject>(key);
            return next;
        });
        return id;
    }

    private static DependencyObject? LiveElementOrNull(string? id)
        => int.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var key)
            && _liveElements.TryGetValue(key, out var reference) && reference.TryGetTarget(out var element) ? element : null;

    private static DependencyObject LiveElement(string? id)
        => LiveElementOrNull(id) ?? throw new ArgumentException("no live element " + id);

    /// <summary>
    /// The roots of the tree: the application's windows, without the agent's own, then what is shown in a window that is not a
    /// Window: an open popup (menu, drop-down, tooltip) or WPF content that another framework hosts
    /// </summary>
    private static List<DependencyObject> LiveRoots()
    {
        var roots = Application.Current.Windows.OfType<Window>().Where(window => window is not HotReloadOverlayWindow).Cast<DependencyObject>().ToList();
        foreach (var source in PresentationSource.CurrentSources.OfType<PresentationSource>())
        {
            // OpenAvalon lists a window's source twice: as its own kind and as the HwndSource around it
            if (source.CheckAccess() && !source.IsDisposed && source.RootVisual is UIElement { IsVisible: true } root and not Window
                && !roots.Contains(root))
            {
                roots.Add(root);
            }
        }

        return roots;
    }

    /// <summary>The elements under one, without the outline this agent draws</summary>
    private static IEnumerable<DependencyObject> LiveChildren(DependencyObject element)
    {
        var count = element is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetChildrenCount(element) : 0;
        for (var i = 0; i < count; i++)
        {
            if (VisualTreeHelper.GetChild(element, i) is { } child and not LiveHighlightAdorner)
            {
                yield return child;
            }
        }
    }

    /// <summary>
    /// A number that grows when the tree has changed since the last request. An element that comes or goes makes WPF lay out its
    /// window, so the tree is only walked after a layout (of any element of this thread) or when a window opened or closed.
    /// </summary>
    private static int LiveTreeVersion()
    {
        if (_liveLayoutProbe is null)
        {
            _liveLayoutProbe = new UIElement();
            _liveLayoutProbe.LayoutUpdated += (_, _) => _liveTreeDirty = true;
        }

        var roots = LiveRoots();
        var hash = roots.Aggregate(17L, (sum, root) => unchecked(sum * 31 + LiveId(root)));
        if (!_liveTreeDirty && hash == _liveRootsHash)
        {
            return _liveTreeVersion;
        }

        _liveTreeDirty = false;
        _liveRootsHash = hash;

        // Forget what died, so the table does not grow with every change of the tree
        foreach (var dead in _liveElements.Where(pair => !pair.Value.TryGetTarget(out _)).Select(pair => pair.Key).ToList())
        {
            _liveElements.Remove(dead);
        }

        var count = 0;
        foreach (var root in roots)
        {
            HashLiveNode(root, ref hash, ref count);
        }

        if (_liveTreeVersion == 0 || hash != _liveTreeHash)
        {
            _liveTreeHash = hash;
            _liveTreeVersion++;
        }

        return _liveTreeVersion;
    }

    private static void HashLiveNode(DependencyObject element, ref long hash, ref int count)
    {
        count++;
        unchecked
        {
            hash = hash * 31 + LiveId(element);
            hash = hash * 31 + (element is FrameworkElement { Name.Length: > 0 } named ? named.Name.GetHashCode() : 0);
            foreach (var child in LiveChildren(element))
            {
                if (count >= LiveTreeNodeLimit)
                {
                    break;
                }

                HashLiveNode(child, ref hash, ref count);
            }

            // The end of the children, so an element that moves to its parent's level is a change
            hash = hash * 31 + 1;
        }
    }

    /// <summary>
    /// {"version"} and the state of a pick: asked about once a second while the IDE shows the tree, and more often while it picks,
    /// so it is cheap and not logged
    /// </summary>
    private static string LivePoll(string? query)
        => "{\"version\":" + LiveTreeVersion().ToString(CultureInfo.InvariantCulture) + LivePickState(query) + "}";

    /// <summary>
    /// {"version", "windows":[node]}, a node being {id, type, name, file, line, column, children}; a root that is no Window
    /// also has "popup":true
    /// </summary>
    private static string LiveTree()
    {
        var json = new StringBuilder("{\"version\":").Append(LiveTreeVersion().ToString(CultureInfo.InvariantCulture)).Append(",\"windows\":[");
        var count = 0;
        var first = true;
        foreach (var window in LiveRoots())
        {
            if (!first) json.Append(',');
            first = false;
            WriteLiveNode(json, window, ref count);
        }

        json.Append("],\"truncated\":").Append(count >= LiveTreeNodeLimit ? "true" : "false").Append('}');
        return json.ToString();
    }

    private static void WriteLiveNode(StringBuilder json, DependencyObject element, ref int count)
    {
        count++;
        json.Append("{\"id\":").Append(LiveId(element).ToString(CultureInfo.InvariantCulture));
        JsonProperty(json, "type", element.GetType().Name);
        JsonProperty(json, "fullType", element.GetType().FullName);
        if (element is FrameworkElement { Name.Length: > 0 } named)
        {
            JsonProperty(json, "name", named.Name);
        }

        if (LiveSource(element) is { } source)
        {
            JsonProperty(json, "file", source.File);
            json.Append(",\"line\":").Append(source.Line.ToString(CultureInfo.InvariantCulture));
            json.Append(",\"column\":").Append(source.Column.ToString(CultureInfo.InvariantCulture));
        }

        if (element is not Window && VisualTreeHelper.GetParent(element) is null)
        {
            json.Append(",\"popup\":true");
        }

        json.Append(",\"children\":[");
        var first = true;
        foreach (var child in LiveChildren(element))
        {
            if (count >= LiveTreeNodeLimit)
            {
                break;
            }

            if (!first) json.Append(',');
            first = false;
            WriteLiveNode(json, child, ref count);
        }

        json.Append("]}");
    }

    /// <summary>Where the XAML that made the element is: a file path when the build recorded one, or else its pack URI</summary>
    private static (string File, int Line, int Column)? LiveSource(DependencyObject element)
    {
        ResolveDiagnosticMethods();
        if (_getXamlSourceInfoMethod is null)
        {
            return null;
        }

        try
        {
            var info = _getXamlSourceInfoMethod.Invoke(null, new object[] { element });
            if (info is null)
            {
                return null;
            }

            var type = info.GetType();
            var uri = type.GetProperty("SourceUri")?.GetValue(info) as Uri;
            var line = (int)(type.GetProperty("LineNumber")?.GetValue(info) ?? 0);
            var column = (int)(type.GetProperty("LinePosition")?.GetValue(info) ?? 0);
            return uri is null || line == 0 ? null : (uri.IsFile ? uri.LocalPath : uri.ToString(), line, column);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// {"properties":[{name, owner, type, value, source, readOnly, attached}]}: the element's dependency properties, each with
    /// its effective value and where that comes from (Local, Style, Binding, Default and so on).
    /// </summary>
    private static string LiveProperties(string? id)
    {
        var element = LiveElement(id);
        var json = new StringBuilder("{\"properties\":[");
        var first = true;
        foreach (var (property, attached) in LiveDependencyProperties(element))
        {
            object? value;
            try
            {
                value = element.GetValue(property);
            }
            catch
            {
                continue;
            }

            if (!first) json.Append(',');
            first = false;
            json.Append('{');
            json.Append("\"name\":").Append(JsonString(property.Name));
            JsonProperty(json, "owner", property.OwnerType.Name);
            JsonProperty(json, "type", property.PropertyType.Name);
            JsonProperty(json, "value", FormatLiveValue(value));
            JsonProperty(json, "source", LiveValueSource(element, property));
            json.Append(",\"readOnly\":").Append(property.ReadOnly || !CanConvertFromString(property.PropertyType) ? "true" : "false");
            json.Append(",\"attached\":").Append(attached ? "true" : "false");
            json.Append('}');
        }

        json.Append("]}");
        return json.ToString();
    }

    /// <summary>The properties the element's type and its bases declare, then the attached ones set on it</summary>
    private static IEnumerable<(DependencyProperty Property, bool Attached)> LiveDependencyProperties(DependencyObject element)
    {
        var seen = new HashSet<DependencyProperty>();
        for (var type = element.GetType(); type is not null && type != typeof(object); type = type.BaseType)
        {
            foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                // A property a type takes from another one (TextBlock.FontSize is TextElement's) is still the type's own
                if (field.FieldType == typeof(DependencyProperty) && field.GetValue(null) is DependencyProperty property
                    && seen.Add(property))
                {
                    yield return (property, false);
                }
            }
        }

        var local = element.GetLocalValueEnumerator();
        var attached = new List<DependencyProperty>();
        while (local.MoveNext())
        {
            if (seen.Add(local.Current.Property))
            {
                attached.Add(local.Current.Property);
            }
        }

        foreach (var property in attached.OrderBy(p => p.OwnerType.Name).ThenBy(p => p.Name))
        {
            yield return (property, true);
        }
    }

    private static string LiveValueSource(DependencyObject element, DependencyProperty property)
    {
        try
        {
            if (BindingOperations.GetBindingExpressionBase(element, property) is not null)
            {
                return "Binding";
            }

            var source = DependencyPropertyHelper.GetValueSource(element, property);
            return source.IsExpression ? "Expression" : source.BaseValueSource.ToString();
        }
        catch
        {
            return "Unknown";
        }
    }

    private static string? FormatLiveValue(object? value)
    {
        if (value is null)
        {
            return null;
        }

        try
        {
            var converter = TypeDescriptor.GetConverter(value.GetType());
            if (converter.CanConvertTo(typeof(string)))
            {
                return converter.ConvertToInvariantString(value);
            }
        }
        catch
        {
        }

        return Convert.ToString(value, CultureInfo.InvariantCulture);
    }

    private static bool CanConvertFromString(Type type)
    {
        if (type == typeof(string) || type == typeof(object))
        {
            return true;
        }

        try
        {
            return TypeDescriptor.GetConverter(type).CanConvertFrom(typeof(string));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Sets the property locally from its text, as a XAML attribute would; answers {"value"} with the value it took</summary>
    private static string LiveSetProperty(string? id, string? name, string? text)
    {
        var element = LiveElement(id);
        var property = LiveDependencyProperties(element).Select(p => p.Property)
            .FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.Ordinal)
                || string.Equals(p.OwnerType.Name + "." + p.Name, name, StringComparison.Ordinal))
            ?? throw new ArgumentException("no property " + name);
        if (property.ReadOnly)
        {
            throw new ArgumentException(name + " is read-only");
        }

        object? value = text;
        if (property.PropertyType != typeof(string) && property.PropertyType != typeof(object))
        {
            value = TypeDescriptor.GetConverter(property.PropertyType).ConvertFromInvariantString(text ?? string.Empty);
        }

        element.SetValue(property, value);
        return "{\"value\":" + JsonString(FormatLiveValue(element.GetValue(property))) + "}";
    }

    /// <summary>Outlines the element in the running application; an empty ID takes the outline away</summary>
    private static string LiveHighlight(string? id)
    {
        if (_liveHighlight is not null)
        {
            AdornerLayer.GetAdornerLayer(_liveHighlight.AdornedElement)?.Remove(_liveHighlight);
            _liveHighlight = null;
            _liveHighlightId = string.Empty;
        }

        if (string.IsNullOrEmpty(id))
        {
            return "{\"highlighted\":false}";
        }

        if (LiveElement(id) is not UIElement element || AdornerLayer.GetAdornerLayer(element) is not { } layer)
        {
            return "{\"highlighted\":false}";
        }

        _liveHighlight = new LiveHighlightAdorner(element);
        _liveHighlightId = id!;
        layer.Add(_liveHighlight);
        return "{\"highlighted\":true}";
    }

    private sealed class LiveHighlightAdorner : Adorner
    {
        private static readonly Pen Outline = CreateOutline();

        public LiveHighlightAdorner(UIElement element)
            : base(element)
        {
            IsHitTestVisible = false;
        }

        private static Pen CreateOutline()
        {
            var pen = new Pen(new SolidColorBrush(Color.FromArgb(0xE0, 0x1E, 0x90, 0xFF)), 2);
            pen.Freeze();
            return pen;
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            var size = AdornedElement.RenderSize;
            drawingContext.DrawRectangle(new SolidColorBrush(Color.FromArgb(0x30, 0x1E, 0x90, 0xFF)), Outline, new Rect(size));
        }
    }

    private static void JsonProperty(StringBuilder json, string name, string? value)
        => json.Append(",\"").Append(name).Append("\":").Append(JsonString(value));

    private static string JsonString(string? value)
    {
        if (value is null)
        {
            return "null";
        }

        var json = new StringBuilder("\"");
        foreach (var c in value)
        {
            switch (c)
            {
                case '"': json.Append("\\\""); break;
                case '\\': json.Append("\\\\"); break;
                case '\n': json.Append("\\n"); break;
                case '\r': json.Append("\\r"); break;
                case '\t': json.Append("\\t"); break;
                default:
                    if (c < ' ')
                    {
                        json.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        json.Append(c);
                    }

                    break;
            }
        }

        return json.Append('"').ToString();
    }
}
