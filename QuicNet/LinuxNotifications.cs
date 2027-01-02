// Avisos del escritorio en Linux: se pueden pulsar, uno sustituye a otro sobre lo mismo y se retiran cuando ya no son ciertos.
using QuicNet.Linux;

namespace QuicNet;

internal sealed class LinuxNotifications
{
    private const string Service = "org.freedesktop.Notifications", ObjectPath = "/org/freedesktop/Notifications";
    private readonly SessionBus _bus;
    private readonly string _icon;
    private readonly bool _markup;
    private readonly object _gate = new();
    private readonly Dictionary<uint, (string? Tag, Action<string>? Chosen)> _shown = [];

    /// <summary>Null when nobody shows notifications in this session.</summary>
    internal static LinuxNotifications? Connect(SessionBus bus, string? icon) =>
        bus.Call(Service, ObjectPath, Service, "GetCapabilities", start: true) is [var capabilities]
            ? new(bus, icon, capabilities.Items.Any(item => item.Text == "body-markup")) : null;

    private LinuxNotifications(SessionBus bus, string? icon, bool markup)
    {
        (_bus, _icon, _markup) = (bus, icon ?? "", markup);
        bus.Subscribe(Service, ObjectPath, Service, "ActionInvoked", values => Chosen((uint)values[0].Number, values[1].Text));
        bus.Subscribe(Service, ObjectPath, Service, "NotificationClosed", values => { lock (_gate) _shown.Remove((uint)values[0].Number); });
    }

    /// <summary>Shows a notice, in the place of the one with the same tag. Zero when the desktop refuses it.</summary>
    /// <param name="actions">Pairs of key and text. "default" is pressing the notice itself.</param>
    /// <param name="picture">File with the photo of the contact. The icon of QuicNet stays as the application.</param>
    internal uint Show(string title, string message, string? tag, bool call, string[] actions, Action<string>? chosen, string? picture = null)
    {
        // The lock also holds back a press that arrives before the number of the notice.
        lock (_gate)
        {
            uint previous = tag == null ? 0 : _shown.FirstOrDefault(entry => entry.Value.Tag == tag).Key;
            if (_bus.Call(Service, ObjectPath, Service, "Notify", out string? failure, Arguments(_icon, previous, title, message, _markup, call, actions, picture), 3000, start: true)
                is not [{ Number: > 0 } number])
            {
                WebUi.WebUiServer.LogEvent("[NOTIFICATIONS] El escritorio ha rechazado el aviso: " + failure);
                return 0;
            }
            if (previous != 0) _shown.Remove(previous);
            _shown[(uint)number.Number] = (tag, chosen);
            return (uint)number.Number;
        }
    }

    internal static string Arguments(string icon, uint previous, string title, string message, bool markup, bool call, string[] actions, string? picture = null)
    {
        if (markup) message = message.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal);
        string hints = "'suppress-sound': <true>, 'desktop-entry': <'quicnet'>" + (call ? ", 'urgency': <byte 2>, 'category': <'call.incoming'>" : "") +
            (picture == null ? "" : $", 'image-path': <{SessionBus.Quote(picture)}>");
        return $"('QuicNet', uint32 {previous}, {SessionBus.Quote(icon)}, {SessionBus.Quote(title)}, {SessionBus.Quote(message)}, " +
            $"@as [{string.Join(", ", actions.Select(SessionBus.Quote))}], {{{hints}}}, {(call ? 0 : 8000)})";
    }

    internal void Close(uint number)
    {
        lock (_gate) if (!_shown.Remove(number)) return;
        _bus.Call(Service, ObjectPath, Service, "CloseNotification", $"(uint32 {number},)");
    }

    internal void Withdraw(string tag)
    {
        uint number;
        lock (_gate) number = _shown.FirstOrDefault(entry => entry.Value.Tag == tag).Key;
        if (number != 0) Close(number);
    }

    private void Chosen(uint number, string action)
    {
        Action<string>? chosen;
        lock (_gate) chosen = _shown.TryGetValue(number, out var notice) ? notice.Chosen : null;
        // The answer can take a while and more signals are waiting on this thread.
        if (chosen != null) _ = Task.Run(() =>
        {
            try { chosen(action); }
            catch (Exception ex) { WebUi.WebUiServer.LogEvent("[NOTIFICATIONS] " + ex.Message); }
        });
    }
}
