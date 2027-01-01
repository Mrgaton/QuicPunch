// El menú de la bandeja en Linux (com.canonical.dbusmenu). El panel lo dibuja con su propio aspecto; aquí solo se describe.
using System.Text;
using QuicNet.Linux;

namespace QuicNet;

internal sealed partial class LinuxTrayIcon
{
    private const string MenuType = "com.canonical.dbusmenu";
    private const string MenuDescription = $$"""
        <node><interface name="{{MenuType}}">
          <property name="Version" type="u" access="read"/><property name="TextDirection" type="s" access="read"/>
          <property name="Status" type="s" access="read"/><property name="IconThemePath" type="as" access="read"/>
          <method name="GetLayout"><arg type="i" direction="in"/><arg type="i" direction="in"/><arg type="as" direction="in"/>
            <arg type="u" direction="out"/><arg type="(ia{sv}av)" direction="out"/></method>
          <method name="GetGroupProperties"><arg type="ai" direction="in"/><arg type="as" direction="in"/><arg type="a(ia{sv})" direction="out"/></method>
          <method name="GetProperty"><arg type="i" direction="in"/><arg type="s" direction="in"/><arg type="v" direction="out"/></method>
          <method name="Event"><arg type="i" direction="in"/><arg type="s" direction="in"/><arg type="v" direction="in"/><arg type="u" direction="in"/></method>
          <method name="EventGroup"><arg type="a(isvu)" direction="in"/><arg type="ai" direction="out"/></method>
          <method name="AboutToShow"><arg type="i" direction="in"/><arg type="b" direction="out"/></method>
          <method name="AboutToShowGroup"><arg type="ai" direction="in"/><arg type="ai" direction="out"/><arg type="ai" direction="out"/></method>
          <signal name="LayoutUpdated"><arg type="u"/><arg type="i"/></signal>
          <signal name="ItemsPropertiesUpdated"><arg type="a(ia{sv})"/><arg type="a(ias)"/></signal>
        </interface></node>
        """;

    private readonly object _menuGate = new();
    // Un menú abierto conserva los números con los que se dibujó: los de antes siguen haciendo lo que decían.
    private Dictionary<int, TrayItem> _items = [], _previous = [];
    private TrayItem[] _roots = [];
    private string _shape = "";
    private uint _revision;
    private int _first = 1;

    internal Func<TrayItem[]> Menu { get; set; }

    /// <summary>Reads what the application offers now. True when the menu that was drawn is no longer right.</summary>
    private bool Refresh()
    {
        TrayItem[] roots;
        try { roots = Menu(); }
        catch (Exception ex)
        {
            WebUi.WebUiServer.LogEvent("[TRAY] No se pudo leer el estado para el menú: " + ex.Message);
            return false;
        }
        string shape = string.Concat(roots.Select((_, at) => Layout(roots, at, 1, -1)));
        lock (_menuGate)
        {
            bool changed = shape != _shape;
            if (changed)
            {
                if (_revision > 0) _first += _items.Count;
                (_shape, _previous) = (shape, _items);
                _revision++;
            }
            // Aunque se vea igual, cada opción actúa sobre el estado de ahora.
            _roots = roots;
            _items = [];
            int number = _first;
            foreach (var item in Flatten(roots)) _items[number++] = item;
            return changed;
        }
    }

    /// <summary>Something that the menu shows has changed. Some panels draw it from a copy without asking first.</summary>
    internal void MenuChanged()
    {
        if (!Refresh()) return;
        uint revision;
        lock (_menuGate) revision = _revision;
        _bus.Emit(MenuPath, MenuType, "LayoutUpdated", $"(uint32 {revision}, 0)");
    }

    // En profundidad: la posición en este orden es el número de cada opción.
    private static IEnumerable<TrayItem> Flatten(TrayItem[] items) => items.SelectMany(item => (TrayItem[])[item, .. Flatten(item.Children ?? [])]);

    /// <param name="depth">Levels of submenus to include, or -1 for all.</param>
    private static string Layout(TrayItem[] items, int at, int first, int depth)
    {
        int number = first + Flatten(items[..at]).Count();
        return Node(number, Properties(items[at]), Children(items[at].Children ?? [], number + 1, depth));
    }

    private static string Children(TrayItem[] items, int first, int depth) => depth == 0 ? ""
        : string.Join(", ", items.Select((_, at) => $"<{Layout(items, at, first, depth - 1)}>"));

    private static string Node(int number, string properties, string children) => $"({number}, {properties}, @av [{children}])";

    private static string Properties(TrayItem item)
    {
        if (item.Text == null) return "{'type': <'separator'>}";
        var text = new StringBuilder("{'label': <").Append(SessionBus.Quote(item.Text.Replace("_", "__", StringComparison.Ordinal))).Append('>');
        if (item.Run == null && item.Children == null) text.Append(", 'enabled': <false>");
        if (item.Children != null) text.Append(", 'children-display': <'submenu'>");
        if (item.Checked) text.Append(", 'toggle-type': <'checkmark'>, 'toggle-state': <1>");
        if (item.Danger) text.Append(", 'disposition': <'alert'>");
        return text.Append('}').ToString();
    }

    private static string? MenuProperty(string name) => name switch
    {
        "Version" => "uint32 3",
        "TextDirection" => "'ltr'",
        "Status" => "'normal'",
        "IconThemePath" => "@as []",
        _ => null
    };

    internal string? MenuMethod(string name, BusValue[] values)
    {
        switch (name)
        {
            case "GetLayout":
                if (values[0].Number == 0) Refresh();
                lock (_menuGate) return Describe((int)values[0].Number, (int)values[1].Number) is { } layout ? $"(uint32 {_revision}, {layout})" : null;
            case "GetGroupProperties":
                lock (_menuGate)
                {
                    var wanted = values[0].Items.Length == 0 ? _items.Keys : values[0].Items.Select(item => (int)item.Number);
                    return $"(@a(ia{{sv}}) [{string.Join(", ", wanted.Where(_items.ContainsKey).Select(number => $"({number}, {Properties(_items[number])})"))}],)";
                }
            case "GetProperty":
                return null; // Los paneles leen las propiedades con las dos de arriba.
            case "Event":
                Happened(values[0], values[1]);
                return "()";
            case "EventGroup":
                foreach (var change in values[0].Items) Happened(change.Items[0], change.Items[1]);
                return "(@ai [],)";
            case "AboutToShow":
                return values[0].Number == 0 && Refresh() ? "(true,)" : "(false,)";
            case "AboutToShowGroup":
                return values[0].Items.Any(item => item.Number == 0) && Refresh() ? "([0], @ai [])" : "(@ai [], @ai [])";
            default: return null;
        }
    }

    private string? Describe(int number, int depth)
    {
        if (number == 0) return Node(0, "{'children-display': <'submenu'>}", Children(_roots, _first, depth));
        return _items.TryGetValue(number, out var item) ? Node(number, Properties(item), Children(item.Children ?? [], number + 1, depth)) : null;
    }

    private void Happened(BusValue number, BusValue what)
    {
        if (what.Text != "clicked") return;
        TrayItem? item;
        lock (_menuGate) item = _items.GetValueOrDefault((int)number.Number) ?? _previous.GetValueOrDefault((int)number.Number);
        if (item?.Run is not { } run) return;
        _ = Task.Run(async () =>
        {
            try { await run().ConfigureAwait(false); }
            catch (Exception ex) { WebUi.WebUiServer.LogEvent($"[TRAY] {item.Text}: {ex.Message}"); }
        });
    }
}
